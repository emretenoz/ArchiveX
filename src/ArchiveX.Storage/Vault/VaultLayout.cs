using System.Globalization;
using ArchiveX.Application.Security;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Storage.Vault;

/// <summary>
/// Folder layout of the managed vault:
/// <c>blobs/ab/cd/&lt;sha256&gt;</c> immutable content, <c>staging/</c> imports in progress,
/// <c>quarantine/</c> blobs that failed verification (kept, never deleted automatically).
/// Staging and blobs share one volume so finalizing is an atomic rename.
/// <para>
/// Phase 9: the vault root is the anchor the user chose (it may be a junction); <c>staging</c>, <c>blobs</c>, the two
/// bucket levels and <c>quarantine</c> must be real folders. Writes and deletes go through <see cref="OwnedDirectory"/>,
/// so a link planted there is refused instead of followed (docs/SECURITY.md).
/// </para>
/// </summary>
public sealed class VaultLayout
{
    public const string StagingExtension = ".partial";
    public const string StagingFolder = "staging";
    public const string BlobsFolder = "blobs";
    public const string QuarantineFolder = "quarantine";

    public VaultLayout(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        Staging = Path.Combine(Root, StagingFolder);
        Blobs = Path.Combine(Root, BlobsFolder);
        Quarantine = Path.Combine(Root, QuarantineFolder);
    }

    public string Root { get; }

    public string Staging { get; }

    public string Blobs { get; }

    public string Quarantine { get; }

    /// <summary>Creates the vault folders, refusing (<see cref="UnsafePathException"/>) any that is a link.</summary>
    public void EnsureCreated()
    {
        using (OwnedDirectory.Open(Root, StagingFolder))
        using (OwnedDirectory.Open(Root, BlobsFolder))
        {
        }
    }

    public string NewStagingPath() => Path.Combine(Staging, Guid.NewGuid().ToString("N") + StagingExtension);

    public string BlobPath(ContentHash hash) => Path.Combine(Root, ManagedBlob.RelativePathFor(hash).Replace('/', Path.DirectorySeparatorChar));

    /// <summary><c>blobs\ab\cd</c> for a hash (relative to the root).</summary>
    public static string BlobDirectoryOf(ContentHash hash) =>
        Path.GetDirectoryName(ManagedBlob.RelativePathFor(hash).Replace('/', Path.DirectorySeparatorChar))!;

    /// <summary>The pinned staging folder.</summary>
    public OwnedDirectory OpenStaging(bool create = true) => OwnedDirectory.Open(Root, StagingFolder, create);

    /// <summary>The pinned <c>blobs\ab\cd</c> folder of <paramref name="hash"/>.</summary>
    public OwnedDirectory OpenBlobDirectory(ContentHash hash, bool create = true) => OwnedDirectory.Open(Root, BlobDirectoryOf(hash), create);

    /// <summary>The pinned quarantine folder.</summary>
    public OwnedDirectory OpenQuarantine() => OwnedDirectory.Open(Root, QuarantineFolder);

    public string QuarantinePathFor(ContentHash hash, DateTimeOffset now)
    {
        var name = $"{hash.Value}-{now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}";
        var path = Path.Combine(Quarantine, name);
        for (var i = 1; File.Exists(path); i++)
        {
            path = Path.Combine(Quarantine, $"{name}-{i}");
        }

        return path;
    }

    /// <summary>
    /// True only for staging files created by ArchiveX — <c>staging\&lt;32 hex digits&gt;.partial</c> — the only files the
    /// importer and recovery may delete. Paths read back from the journal are checked with this before anything is removed.
    /// </summary>
    public bool IsStagingFile(string path)
    {
        var check = PathPolicy.Check(path);
        if (!check.IsValid)
        {
            return false;
        }

        var full = check.FullPath!;
        return string.Equals(PathKey.From(Path.GetDirectoryName(full)!), PathKey.From(Staging), StringComparison.Ordinal)
            && IsStagingName(Path.GetFileName(full));
    }

    /// <summary><c>&lt;32 hex digits&gt;.partial</c>, the form <see cref="NewStagingPath"/> produces.</summary>
    public static bool IsStagingName(string? name) =>
        name is { Length: 32 + 8 }
        && name.EndsWith(StagingExtension, StringComparison.OrdinalIgnoreCase)
        && Guid.TryParseExact(name.AsSpan(0, 32), "N", out _);

    /// <summary>True when <paramref name="path"/> is inside the vault (component-wise, as written).</summary>
    public bool Contains(string path) => PathPolicy.IsWithin(Root, path);
}
