using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Phase 10: the backups folder (<c>library\backups</c>). Every backup is a single <c>.db</c> file plus an optional
/// <c>.db.manifest.json</c> sidecar (format 1, <see cref="BackupManifest"/>). Listing never opens or hashes a backup; it trusts
/// nothing but the file system: links, folders and partial files are never listed, a manifest is used only when it names the
/// file it sits next to, and its size must still match. Deleting goes through the pinned folder by handle and only removes
/// names that have the backup form.
/// </summary>
internal sealed class BackupStore
{
    public const string ManifestSuffix = ".manifest.json";
    private const long MaxManifestBytes = 64 * 1024;

    private readonly IAppPaths _paths;
    private readonly int _supportedSchema;

    public BackupStore(IAppPaths paths, int supportedSchema)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _supportedSchema = supportedSchema;
    }

    public string Folder => _paths.DatabaseBackupsDirectory;

    /// <summary>
    /// Phase 10: the backups folder itself is a junction or symbolic link. Nothing is listed, restored, written or deleted through
    /// it (writes are refused by <see cref="OwnedDirectory"/> anyway; this keeps reads and restores consistent with that).
    /// </summary>
    public bool FolderIsLink => Directory.Exists(Folder) && SafeFileSystem.Inspect(Folder).IsReparsePoint;

    public static string ManifestPathOf(string backupPath) => backupPath + ManifestSuffix;

    /// <summary>The origin recorded for <paramref name="reason"/> (the reason passed to backup creation).</summary>
    public static BackupOrigin OriginOf(string reason) => reason switch
    {
        "manual" => BackupOrigin.Manual,
        "beforeindexrebuild" => BackupOrigin.BeforeIndexRebuild,
        "beforerestore" => BackupOrigin.BeforeRestore,
        _ when reason.StartsWith("beforev", StringComparison.Ordinal) => BackupOrigin.BeforeMigration,
        _ => BackupOrigin.Other,
    };

    /// <summary>Origin of an older backup without a manifest, from the names ArchiveX has always used.</summary>
    public static BackupOrigin OriginFromName(string fileName) =>
        fileName.Contains("-before-v", StringComparison.Ordinal) ? BackupOrigin.BeforeMigration
        : fileName.Contains("-manual-", StringComparison.Ordinal) ? BackupOrigin.Manual
        : fileName.Contains("-beforeindexrebuild-", StringComparison.Ordinal) ? BackupOrigin.BeforeIndexRebuild
        : fileName.Contains("-beforerestore-", StringComparison.Ordinal) ? BackupOrigin.BeforeRestore
        : BackupOrigin.Other;

    /// <summary>Writes the manifest next to <paramref name="backupPath"/> (temporary name, then rename over an older one).</summary>
    public void WriteManifest(string backupPath, BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        using var folder = OpenFolder(create: true);
        var name = Path.GetFileName(backupPath) + ManifestSuffix;
        var temp = name + ".tmp";
        folder.DeleteFile(temp);
        using (var stream = folder.CreateNew(temp))
        {
            JsonSerializer.Serialize(stream, manifest with { FileName = Path.GetFileName(backupPath) }, JobJson.Options);
            stream.Flush(flushToDisk: true);
        }

        folder.MoveFile(temp, folder, name, replace: true);
    }

    /// <summary>The manifest of a backup, or null when absent, unreadable, oversized, or describing another file.</summary>
    public static BackupManifest? ReadManifest(string backupPath)
    {
        var path = ManifestPathOf(backupPath);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxManifestBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(path), JobJson.Options);
            return manifest is not null
                && manifest.FormatVersion is >= 1 and <= BackupManifest.CurrentFormatVersion
                && string.Equals(manifest.Content, BackupManifest.CatalogContent, StringComparison.Ordinal)
                && !manifest.IncludesFileContent
                && string.Equals(manifest.FileName, Path.GetFileName(backupPath), StringComparison.OrdinalIgnoreCase)
                    ? manifest
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Regular <c>.db</c> files of the backups folder, newest first, with what their manifests say.</summary>
    public IReadOnlyList<BackupInfo> List(IReadOnlySet<string>? damagedInSession = null)
    {
        if (!Directory.Exists(Folder) || FolderIsLink)
        {
            return [];
        }

        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Directory, IgnoreInaccessible = true };
        var listed = new DirectoryInfo(Folder).EnumerateFiles("*.db", options)
            .Where(f => string.Equals(f.Extension, ".db", StringComparison.OrdinalIgnoreCase)) // "*.db" also matches "*.dbx" on Windows
            .Select(f =>
            {
                var manifest = ReadManifest(f.FullName);
                var status = manifest is null ? BackupRecordStatus.NotVerified
                    : manifest.SchemaVersion > _supportedSchema ? BackupRecordStatus.Newer
                    : manifest.SizeBytes != f.Length ? BackupRecordStatus.Changed
                    : manifest.VerifiedUtc is null ? BackupRecordStatus.NotVerified
                    : BackupRecordStatus.Verified;
                if (damagedInSession?.Contains(f.FullName) == true)
                {
                    status = BackupRecordStatus.Damaged;
                }

                return new BackupInfo(f.FullName, f.Name, f.Length, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero))
                {
                    Manifest = manifest,
                    Origin = manifest?.Origin ?? OriginFromName(f.Name),
                    Status = status,
                };
            })
            .OrderByDescending(b => b.CreatedUtc)
            .ThenByDescending(b => b.FileName, StringComparer.Ordinal)
            .ToList();

        var latest = listed.FirstOrDefault(b => b.Status == BackupRecordStatus.Verified);
        return listed.Select(b => ReferenceEquals(b, latest) ? b with { IsLatestVerified = true } : b).ToArray();
    }

    /// <summary>
    /// Retention: keeps the newest <see cref="BackupRetentionPolicy.KeepNewest"/> ArchiveX backups. Never proposes the newest
    /// verified backup, backups without a manifest (placed or kept by the user), backups needing attention (changed, damaged,
    /// newer), the backup of a scheduled restore, or anything at all when no verified backup exists.
    /// </summary>
    public static RetentionPlan Plan(IReadOnlyList<BackupInfo> backups, BackupRetentionPolicy policy, string? scheduledRestorePath)
    {
        ArgumentNullException.ThrowIfNull(backups);
        ArgumentNullException.ThrowIfNull(policy);
        var kept = new List<(BackupInfo, string)>();
        var delete = new List<BackupInfo>();
        var protectedBackup = backups.FirstOrDefault(b => b.IsLatestVerified);
        if (!policy.IsEnabled || protectedBackup is null)
        {
            kept.AddRange(backups.Select(b => (b, policy.IsEnabled ? "retention.no-verified" : "retention.disabled")));
            return new RetentionPlan([], kept, protectedBackup?.FileName);
        }

        var managedSeen = 0;
        foreach (var backup in backups.OrderByDescending(b => b.CreatedUtc).ThenByDescending(b => b.FileName, StringComparer.Ordinal))
        {
            string? reason = null;
            if (ReferenceEquals(backup, protectedBackup))
            {
                reason = "retention.protected";
            }
            else if (backup.Manifest is null || backup.Origin == BackupOrigin.Other)
            {
                reason = "retention.not-archivex";
            }
            else if (backup.Status is BackupRecordStatus.Changed or BackupRecordStatus.Damaged or BackupRecordStatus.Newer)
            {
                reason = "retention.needs-attention";
            }
            else if (scheduledRestorePath is not null && string.Equals(Path.GetFullPath(scheduledRestorePath), Path.GetFullPath(backup.Path), StringComparison.OrdinalIgnoreCase))
            {
                reason = "retention.scheduled-restore";
            }

            if (backup.Manifest is not null && backup.Origin != BackupOrigin.Other)
            {
                managedSeen++;
            }

            if (reason is null && managedSeen <= policy.KeepNewest)
            {
                reason = "retention.within-limit";
            }

            if (reason is null)
            {
                delete.Add(backup);
            }
            else
            {
                kept.Add((backup, reason));
            }
        }

        return new RetentionPlan(delete, kept, protectedBackup.FileName);
    }

    /// <summary>
    /// Deletes one backup (and its manifest) by handle inside the pinned backups folder. Refused unless the name has the
    /// backup form and the file is a plain file of the expected size.
    /// </summary>
    public bool Delete(BackupInfo backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        var full = Path.GetFullPath(backup.Path);
        if (!PathPolicy.IsWithin(Folder, full, allowEqual: false)
            || !string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Folder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(full), ".db", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var info = new FileInfo(full);
        if (!info.Exists || info.Length != backup.SizeBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        using var folder = OpenFolder(create: false);
        var deleted = folder.DeleteFile(info.Name);
        folder.DeleteFile(info.Name + ManifestSuffix);
        return deleted;
    }

    /// <summary>Partial backups left by an interrupted backup (process killed). Never listed as backups.</summary>
    public IReadOnlyList<FileInfo> FindPartials()
    {
        if (!Directory.Exists(Folder))
        {
            return [];
        }

        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Directory, IgnoreInaccessible = true };
        return new DirectoryInfo(Folder).EnumerateFiles("*" + DatabaseBackup.PartialSuffix, options)
            .Concat(new DirectoryInfo(Folder).EnumerateFiles("*" + DatabaseBackup.PartialSuffix + "-journal", options))
            .Concat(new DirectoryInfo(Folder).EnumerateFiles("*" + ManifestSuffix + ".tmp", options))
            .ToArray();
    }

    public bool DeletePartial(string path)
    {
        var name = Path.GetFileName(path);
        if (!(name.EndsWith(DatabaseBackup.PartialSuffix, StringComparison.Ordinal)
                || name.EndsWith(DatabaseBackup.PartialSuffix + "-journal", StringComparison.Ordinal)
                || name.EndsWith(ManifestSuffix + ".tmp", StringComparison.Ordinal))
            || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(Folder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        using var folder = OpenFolder(create: false);
        return folder.DeleteFile(name);
    }

    private OwnedDirectory OpenFolder(bool create)
    {
        var (anchor, relative) = DatabaseRestorer.Anchor(_paths, Folder);
        return OwnedDirectory.Open(anchor, relative, create);
    }
}
