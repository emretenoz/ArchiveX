using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>ADR-171: folder exclusions of a registered folder. Catalog only: no file on disk is read for content or changed.</summary>
public sealed partial class SqliteSourceService
{
    public const int MaxExcludedFolders = 200;

    /// <summary>Carries the counts of a preview out of a transaction that must not commit.</summary>
    private sealed class PreviewOnlyException(ExclusionChange change) : Exception
    {
        public ExclusionChange Change { get; } = change;
    }

    public Task<ExclusionSettings> GetExclusionSettingsAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => ReadSettings(c, null, sourceId), cancellationToken);

    public async Task<ExclusionChange> PreviewExclusionSettingsAsync(Guid sourceId, ExclusionSettings settings, CancellationToken cancellationToken = default)
    {
        try
        {
            await ApplySettingsAsync(sourceId, settings, preview: true, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("A preview must not commit.");
        }
        catch (PreviewOnlyException result)
        {
            return result.Change;
        }
    }

    public Task<ExclusionChange> SetExclusionSettingsAsync(Guid sourceId, ExclusionSettings settings, CancellationToken cancellationToken = default) =>
        ApplySettingsAsync(sourceId, settings, preview: false, cancellationToken);

    private async Task<ExclusionChange> ApplySettingsAsync(Guid sourceId, ExclusionSettings settings, bool preview, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var source = await GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
        var root = source.RootPath;
        var folders = settings.Folders.Select(f => (Relative: NormalizeRelative(f.RelativePath), Given: f))
            .DistinctBy(f => f.Relative, StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count > MaxExcludedFolders)
        {
            throw new ArgumentException($"At most {MaxExcludedFolders} folders can be excluded.", nameof(settings));
        }

        // The disk is asked before the write transaction: which folder has each path now.
        var ids = folders.ToDictionary(f => f.Relative, f => SafeFileSystem.TryGetFileIdentity(Path.Combine(root, f.Relative))?.FileId,
            StringComparer.OrdinalIgnoreCase);
        var systemTargets = ExclusionPlan.SystemTargets(root, _protection.System);

        return await _db.WriteAsync(
            (c, tx) =>
            {
                var before = ReadSettings(c, tx, sourceId).Folders.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
                // A folder already saved keeps the identity it was saved with unless the caller passes none (the user confirmed the
                // folder now at that path), so saving an unrelated change never adopts a different folder.
                var saved = folders.Select(f => new ExcludedFolder(f.Relative,
                    before.GetValueOrDefault(f.Relative) is { FileId: { } kept } && f.Given.FileId is not null ? kept : ids[f.Relative] ?? before.GetValueOrDefault(f.Relative)?.FileId)
                {
                    Id = before.GetValueOrDefault(f.Relative)?.Id is { } id && id != Guid.Empty ? id : Guid.CreateVersion7(),
                }).ToList();

                c.Execute(tx, "DELETE FROM SourceExclusions WHERE source_id = $s", ("$s", sourceId.ToDb()));
                foreach (var folder in saved)
                {
                    c.Execute(tx, "INSERT INTO SourceExclusions (id, source_id, rel_path, rel_key, file_id) VALUES ($id, $s, $p, $k, $f)",
                        ("$id", folder.Id.ToDb()), ("$s", sourceId.ToDb()), ("$p", folder.RelativePath), ("$k", folder.RelativePath.ToUpperInvariant()),
                        ("$f", folder.FileId));
                }

                c.Execute(tx, "UPDATE Sources SET default_exclusions = $d WHERE id = $s",
                    ("$d", (int)(settings.Defaults & SystemExclusions.All)), ("$s", sourceId.ToDb()));
                MarkLocations(c, tx, sourceId, root, settings.Defaults, saved, systemTargets);
                // A scan that started before this change no longer speaks for the folder (see IsScanCurrentAsync).
                c.Execute(tx, "UPDATE Sources SET scan_number = scan_number + 1 WHERE id = $s", ("$s", sourceId.ToDb()));
                var change = ApplyToItems(c, tx, sourceId);
                return preview ? throw new PreviewOnlyException(change) : change;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static string NormalizeRelative(string relative)
    {
        var trimmed = (relative ?? string.Empty).Trim().Replace('/', '\\').Trim('\\');
        if (trimmed.Length == 0 || Path.IsPathRooted(trimmed) || trimmed.Contains(':', StringComparison.Ordinal)
            || trimmed.Split('\\').Any(p => p.Length == 0 || p is "." or ".." || !PathPolicy.IsSafeName(p)))
        {
            throw new ArgumentException("An excluded folder must be a folder below the registered folder.", nameof(relative));
        }

        return trimmed;
    }

    /// <summary>Sets <c>excluded_by</c> on the locations below each excluded folder and clears it where the exclusion is gone.</summary>
    private static void MarkLocations(SqliteConnection c, SqliteTransaction tx, Guid sourceId, string root, SystemExclusions defaults,
        List<ExcludedFolder> folders, IReadOnlyList<(SystemExclusions Bit, string Folder)> systemTargets)
    {
        var targets = systemTargets.Where(t => defaults.HasFlag(t.Bit))
            .Select(t => (Key: "sys:" + ((int)t.Bit).ToString(CultureInfo.InvariantCulture), t.Folder)).ToList();
        targets.AddRange(folders.Select(f => (f.Id.ToDb(), Path.Combine(root, f.RelativePath))));

        // A mark whose exclusion is gone is cleared first, so the folder can be marked again by another one that still covers it.
        c.Execute(tx, "UPDATE FileLocations SET excluded_by = NULL WHERE source_id = $s AND excluded_by IS NOT NULL AND excluded_by NOT IN (SELECT value FROM json_each($keys))",
            ("$s", sourceId.ToDb()), ("$keys", System.Text.Json.JsonSerializer.Serialize(targets.Select(t => t.Key).Distinct())));
        foreach (var (key, folder) in targets)
        {
            var prefix = PathKey.From(folder);
            prefix = prefix.EndsWith('\\') ? prefix : prefix + "\\";
            c.Execute(tx, """
                UPDATE FileLocations INDEXED BY UX_FileLocations_PathKey SET excluded_by = $by
                WHERE source_id = $s AND kind = 2 AND excluded_by IS NULL AND path_key >= $lo AND path_key < $hi
                """, ("$by", key), ("$s", sourceId.ToDb()), ("$lo", prefix), ("$hi", prefix[..^1] + "]"));
        }
    }

    /// <summary>
    /// Items with no indexed copy left go to Trash, marked as excluded (never as removed by the user); items marked so that have an
    /// indexed copy again come back. Tags, collections, favorite and description are not touched either way.
    /// </summary>
    private ExclusionChange ApplyToItems(SqliteConnection c, SqliteTransaction tx, Guid sourceId)
    {
        var now = _clock.UtcNow.ToDb();
        var trashed = c.Execute(tx, """
            UPDATE LibraryItems SET trashed_utc = $now, exclusion_trashed = 1, modified_utc = $now
            WHERE trashed_utc IS NULL
              AND id IN (SELECT item_id FROM FileLocations WHERE source_id = $s AND excluded_by IS NOT NULL)
              AND NOT EXISTS (SELECT 1 FROM FileLocations o LEFT JOIN Sources os ON os.id = o.source_id
                              WHERE o.item_id = LibraryItems.id AND o.excluded_by IS NULL AND o.availability <> 5
                                AND (os.storage_state IS NULL OR os.storage_state <> 7))
            """, ("$now", now), ("$s", sourceId.ToDb()));
        var restored = c.Execute(tx, """
            UPDATE LibraryItems SET trashed_utc = NULL, exclusion_trashed = 0, modified_utc = $now
            WHERE exclusion_trashed = 1
              AND EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = LibraryItems.id AND l.source_id = $s AND l.excluded_by IS NULL)
            """, ("$now", now), ("$s", sourceId.ToDb()));
        return new ExclusionChange(trashed, restored);
    }

    /// <summary>Brings the marks of the locations up to date; a scan calls it once it knows the storage is there.</summary>
    public async Task RefreshExclusionsAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var source = await GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
        var settings = await GetExclusionSettingsAsync(sourceId, cancellationToken).ConfigureAwait(false);
        if (settings.Defaults == SystemExclusions.None && settings.Folders.Count == 0)
        {
            return;
        }

        var systemTargets = ExclusionPlan.SystemTargets(source.RootPath, _protection.System);
        await _db.WriteAsync(
            (c, tx) =>
            {
                var current = ReadSettings(c, tx, sourceId);
                MarkLocations(c, tx, sourceId, source.RootPath, current.Defaults, [.. current.Folders], systemTargets);
                ApplyToItems(c, tx, sourceId);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> IsScanCurrentAsync(Guid sourceId, long scanNumber, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => c.Scalar<long?>(null, "SELECT scan_number FROM Sources WHERE id = $id", ("$id", sourceId.ToDb())) == scanNumber,
            cancellationToken);

    internal static ExclusionSettings ReadSettings(SqliteConnection c, SqliteTransaction? tx, Guid sourceId)
    {
        var defaults = (SystemExclusions)(c.Scalar<long?>(tx, "SELECT default_exclusions FROM Sources WHERE id = $id", ("$id", sourceId.ToDb())) ?? 0);
        var folders = new List<ExcludedFolder>();
        using var command = c.Command(tx, "SELECT id, rel_path, file_id FROM SourceExclusions WHERE source_id = $s ORDER BY rel_key", ("$s", sourceId.ToDb()));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            folders.Add(new ExcludedFolder(r.GetString(1), r.GetNullableString(2)) { Id = r.GetString(0).ToGuid() });
        }

        return new ExclusionSettings(defaults, folders);
    }
}
