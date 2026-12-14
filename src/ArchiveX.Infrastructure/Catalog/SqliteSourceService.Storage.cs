using System.Globalization;
using System.Text.Json;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>Phase 15: source states, identity, relocation and removal (ADR-107 … ADR-111).</summary>
public sealed partial class SqliteSourceService : ISourceStateStore
{
    /// <summary>Locations changed per transaction when a whole source changes availability (keeps other writers responsive).</summary>
    public const int AvailabilityBatchSize = 5_000;

    /// <summary>Paths rewritten per transaction during a relocation (each also reindexes the item's search document).</summary>
    public const int RelocationBatchSize = 2_000;

    /// <summary>
    /// The item availability <see cref="Availability.Combine"/> computes, as one SQL expression over the item's locations (set-based
    /// refresh of many items at once; equivalence with <see cref="CatalogWriter.RefreshDerivedState"/> is tested).
    /// </summary>
    internal const string CombinedAvailabilitySql = """
        (SELECT CASE
                  WHEN count(*) = 0 THEN 0
                  WHEN sum(l.availability = 5) = count(*) THEN 5
                  ELSE CASE max(CASE l.availability WHEN 1 THEN 5 WHEN 4 THEN 4 WHEN 3 THEN 3 WHEN 2 THEN 2 WHEN 0 THEN 1 ELSE 0 END)
                         WHEN 5 THEN 1 WHEN 4 THEN 4 WHEN 3 THEN 3 WHEN 2 THEN 2 ELSE 0 END
                END
           FROM FileLocations l WHERE l.item_id = LibraryItems.id)
        """;

    private sealed record Registration(Guid Id, string RootPath, string RootKey, SourceState State, StorageIdentity Identity, string? RelocatingFromKey);

    // ------------------------------------------------------------------ registration overlap (ADR-109)

    private Task<IReadOnlyList<Registration>> ListRegistrationsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<IReadOnlyList<Registration>>(c => ReadRegistrations(c, null), cancellationToken);

    private static List<Registration> ReadRegistrations(SqliteConnection c, SqliteTransaction? tx)
    {
        var list = new List<Registration>();
        using var command = c.Command(tx, "SELECT id, root_path, root_key, storage_state, volume_serial, root_file_id, resolved_key, relocating_from_key FROM Sources");
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Registration(r.GetString(0).ToGuid(), r.GetString(1), r.GetString(2), (SourceState)r.GetInt32(3),
                new StorageIdentity
                {
                    VolumeSerial = r.GetNullableInt64(4) is { } s ? unchecked((ulong)s) : null,
                    RootFileId = r.GetNullableString(5),
                    ResolvedKey = r.GetNullableString(6),
                },
                r.GetNullableString(7)));
        }

        return list;
    }

    /// <summary>
    /// For registered folders on the same volume as the new one: their folder chains (root and parents), read now with the
    /// storage-class timeout. Lets "the new folder contains a registered one" be seen through any spelling.
    /// </summary>
    private async Task<Dictionary<Guid, IReadOnlyList<FolderIdentity>>> ChainsOfSameVolumeAsync(IReadOnlyList<Registration> existing,
        StorageIdentity observed, string newKey, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, IReadOnlyList<FolderIdentity>>();
        if (observed.VolumeSerial is not { } serial)
        {
            return result;
        }

        foreach (var row in existing)
        {
            if (row.Identity.VolumeSerial is { } s && StorageIdentities.SameSerial(s, serial) && !string.Equals(row.RootKey, newKey, StringComparison.Ordinal))
            {
                result[row.Id] = await _inspector.GetFolderChainAsync(row.RootPath, cancellationToken).ConfigureAwait(false);
            }
        }

        return result;
    }

    /// <summary>Why the new folder overlaps a registered one, or null.</summary>
    private static string? Overlap(Registration row, string full, string key, StorageIdentity observed, IReadOnlyList<FolderIdentity> newChain,
        IReadOnlyList<FolderIdentity>? existingChain)
    {
        if (LibrarySettings.Overlaps(full, row.RootPath) || (row.RelocatingFromKey is { } old && PathPolicy.Overlaps(key, old)))
        {
            return "same location";
        }

        if (observed.ResolvedKey is { } resolved && row.Identity.ResolvedKey is { } other && PathPolicy.Overlaps(resolved, other))
        {
            return "same location through a drive mapping, subst drive or link";
        }

        if (row.Identity.VolumeSerial is { } serial && row.Identity.RootFileId is { } rootId
            && newChain.Any(f => StorageIdentities.SameSerial(f.Serial, serial) && string.Equals(f.FileId, rootId, StringComparison.OrdinalIgnoreCase)))
        {
            return "same folder on the same volume under another path";
        }

        if (existingChain is not null && newChain.Count > 0
            && existingChain.Any(f => StorageIdentities.SameSerial(f.Serial, newChain[0].Serial) && string.Equals(f.FileId, newChain[0].FileId, StringComparison.OrdinalIgnoreCase)))
        {
            return "contains a registered folder under another path";
        }

        return null;
    }

    private static void WriteFacts(SqliteConnection c, SqliteTransaction tx, Guid id, SourceState state, StorageIdentity? identity, StorageFacts facts,
        string? detail, string? candidate, DateTimeOffset checkedUtc)
    {
        c.Execute(tx, """
            UPDATE Sources SET storage_state = $state,
                storage_class = CASE WHEN $class = 0 THEN storage_class ELSE $class END,
                volume_serial = CASE WHEN $hasId THEN $serial ELSE volume_serial END,
                root_file_id = CASE WHEN $hasId THEN $fid ELSE root_file_id END,
                volume_guid = CASE WHEN $hasId THEN $guid ELSE volume_guid END,
                file_system = CASE WHEN $hasId THEN $fs ELSE file_system END,
                resolved_key = CASE WHEN $hasId THEN $resolved ELSE resolved_key END,
                mount_point = coalesce($mount, mount_point),
                state_detail = $detail, checked_utc = $t,
                total_bytes = $total, free_bytes = $free, is_read_only = $ro,
                candidate_path = $candidate
            WHERE id = $id
            """,
            ("$state", (int)state), ("$class", (int)facts.Class), ("$hasId", identity is null ? 0 : 1),
            ("$serial", identity?.VolumeSerial is { } s ? unchecked((long)s) : null), ("$fid", identity?.RootFileId),
            ("$guid", identity?.VolumeGuid), ("$fs", identity?.FileSystem), ("$resolved", identity?.ResolvedKey),
            ("$mount", state == SourceState.Available ? facts.MountPoint : null),
            ("$detail", ActivityLimits.Truncate(detail, 200) is { Length: > 0 } d ? d : null), ("$t", checkedUtc.ToDb()),
            ("$total", facts.TotalBytes), ("$free", facts.FreeBytes), ("$ro", facts.IsReadOnly is { } ro ? (ro ? 1 : 0) : null),
            ("$candidate", candidate), ("$id", id.ToDb()));
    }

    // ------------------------------------------------------------------ ISourceStateStore

    public async Task<SourceStateChange> RecordCheckAsync(Guid sourceId, SourceCheck check, DateTimeOffset checkedUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(check);
        var (previous, name) = await _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                if (source.IsRemoved)
                {
                    return (source.State, source.DisplayName);
                }

                WriteFacts(c, tx, sourceId, check.State, check.Identity, check.Facts, check.Detail, check.CandidatePath, checkedUtc);
                if (source.State != check.State)
                {
                    var (result, kind, text) = StateActivity(source.State, check.State);
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, result, kind, $"{text}: {source.DisplayName}")
                    {
                        Arguments = [source.DisplayName, ((int)check.State).ToString(CultureInfo.InvariantCulture)],
                        ErrorDetails = check.Detail,
                    });
                }

                return (source.State, source.DisplayName);
            },
            cancellationToken).ConfigureAwait(false);

        if (previous == SourceState.Removed)
        {
            return new SourceStateChange(sourceId, previous, previous, 0);
        }

        long changed = 0;
        if (check.LocationAvailability is { } target)
        {
            // Source-level problems only ever move files between temporary states; Deleted is never written or overwritten,
            // and Missing is only set when the registered volume itself says the folder is gone.
            AvailabilityStatus[] from = target switch
            {
                AvailabilityStatus.Missing => [AvailabilityStatus.Available, AvailabilityStatus.Unknown, AvailabilityStatus.Offline, AvailabilityStatus.Inaccessible],
                AvailabilityStatus.Inaccessible => [AvailabilityStatus.Available, AvailabilityStatus.Unknown, AvailabilityStatus.Offline],
                _ => [AvailabilityStatus.Available, AvailabilityStatus.Unknown, AvailabilityStatus.Inaccessible],
            };
            changed = await SetLocationAvailabilityAsync(sourceId, from, target, cancellationToken).ConfigureAwait(false);
        }

        if (previous != check.State)
        {
            _logger.LogInformation("Source {Name} is now {State} (was {Previous}); {Changed} location(s) updated", name, check.State, previous, changed);
        }

        return new SourceStateChange(sourceId, previous, check.State, changed);
    }

    private static (ActivityResult Result, string Kind, string Text) StateActivity(SourceState previous, SourceState current) => current switch
    {
        SourceState.Available when previous is SourceState.Unknown => (ActivityResult.Info, "source.checked", "Folder checked and available"),
        SourceState.Available => (ActivityResult.Succeeded, "source.reconnected", "Folder available again"),
        SourceState.Offline => (ActivityResult.Warning, "source.offline", "Folder's drive is not connected (nothing was deleted)"),
        SourceState.Unreachable => (ActivityResult.Warning, "source.unreachable", "Network folder cannot be reached (nothing was deleted)"),
        SourceState.AccessDenied => (ActivityResult.Warning, "source.accessdenied", "Access to folder denied"),
        SourceState.FolderMissing => (ActivityResult.Warning, "source.foldermissing", "Folder not found on its drive"),
        SourceState.IdentityMismatch => (ActivityResult.Warning, "source.identitymismatch", "A different drive or folder answers at this path; nothing was scanned"),
        _ => (ActivityResult.Info, "source.state", "Folder state changed"),
    };

    public async Task<long> SetLocationAvailabilityAsync(Guid sourceId, IReadOnlyCollection<AvailabilityStatus> fromStates, AvailabilityStatus target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fromStates);
        var to = target;
        if (to == AvailabilityStatus.Deleted || fromStates.Contains(AvailabilityStatus.Deleted))
        {
            throw new ArgumentException("Source-level availability changes never involve Deleted.", nameof(target));
        }

        var states = JsonSerializer.Serialize(fromStates.Where(f => f != to).Select(f => (int)f).Distinct().ToArray());
        long total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var changed = await _db.WriteAsync(
                (c, tx) =>
                {
                    var items = new List<string>();
                    using (var command = c.Command(tx, """
                        UPDATE FileLocations SET availability = $to
                        WHERE id IN (SELECT id FROM FileLocations WHERE source_id = $s AND kind = 2
                                       AND availability IN (SELECT value FROM json_each($from)) LIMIT $n)
                        RETURNING item_id
                        """, ("$to", (int)to), ("$s", sourceId.ToDb()), ("$from", states), ("$n", AvailabilityBatchSize)))
                    using (var r = command.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            items.Add(r.GetString(0));
                        }
                    }

                    if (items.Count > 0)
                    {
                        c.Execute(tx, $"UPDATE LibraryItems SET availability = {CombinedAvailabilitySql} WHERE id IN (SELECT value FROM json_each($ids))",
                            ("$ids", JsonSerializer.Serialize(items.Distinct(StringComparer.Ordinal))));
                    }

                    return items.Count;
                },
                CancellationToken.None).ConfigureAwait(false);
            total += changed;
            if (changed < AvailabilityBatchSize)
            {
                return total;
            }
        }
    }

    public Task BeginRelocationAsync(Guid sourceId, string newRoot, StorageIdentity identity, string? mountPoint, bool automatic,
        CancellationToken cancellationToken = default) =>
        RelocateCoreAsync(sourceId, newRoot, identity, mountPoint, automatic, reviveRemoved: false, cancellationToken);

    public Task<int> ReattachRemovedAsync(Guid sourceId, string newRoot, StorageIdentity identity, string? mountPoint, CancellationToken cancellationToken = default) =>
        RelocateCoreAsync(sourceId, newRoot, identity, mountPoint, automatic: false, reviveRemoved: true, cancellationToken);

    /// <summary>
    /// Relocation and (safety re-audit SR-03) reattachment of a removed folder in one transaction: every check runs before anything is
    /// written, so a refused new place leaves a removed folder removed and its items in Trash. Returns the items brought back.
    /// </summary>
    private async Task<int> RelocateCoreAsync(Guid sourceId, string newRoot, StorageIdentity identity, string? mountPoint, bool automatic, bool reviveRemoved,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newRoot);
        ArgumentNullException.ThrowIfNull(identity);
        var check = PathPolicy.Check(newRoot.Trim());
        if (!check.IsValid)
        {
            throw new ArgumentException(PathPolicy.Describe(check, "folder path"), nameof(newRoot));
        }

        var full = check.FullPath!;
        var key = PathKey.From(full);
        var chain = await _inspector.GetFolderChainAsync(full, cancellationToken).ConfigureAwait(false);
        var existing = await ListRegistrationsAsync(cancellationToken).ConfigureAwait(false);
        var reverse = await ChainsOfSameVolumeAsync(existing.Where(r => r.Id != sourceId).ToList(), identity, key, cancellationToken).ConfigureAwait(false);
        var back = await _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                if (source.IsRemoved && !reviveRemoved)
                {
                    throw new CatalogConflictException("The folder was removed from ArchiveX; add it again first.");
                }

                // ADR-171: a folder that contains ArchiveX's own folders is allowed (they are always left out); one inside them is not.
                if (_protection.Classify(full, LibrarySettings.VaultRoot(c, tx, _paths)) == ProtectionKind.Owned)
                {
                    throw new CatalogConflictException("The folder is inside ArchiveX's own data or managed vault and cannot be indexed.");
                }

                foreach (var row in ReadRegistrations(c, tx).Where(r => r.Id != sourceId))
                {
                    if (Overlap(row, full, key, identity, chain, reverse.GetValueOrDefault(row.Id)) is { } reason)
                    {
                        throw new CatalogConflictException($"The folder overlaps the registered folder '{row.RootPath}' ({reason}).");
                    }
                }

                var back = 0;
                if (reviveRemoved && source.IsRemoved)
                {
                    // SR-03: only now, after every check passed, does the removed folder come back (same transaction as the new place).
                    c.Execute(tx, "UPDATE Sources SET storage_state = 0, is_enabled = 1, state_detail = NULL, candidate_path = NULL WHERE id = $id",
                        ("$id", sourceId.ToDb()));
                    back = BringBackRemovedItems(c, tx, sourceId, _clock.UtcNow);
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.restored",
                        "Removed folder located at a new place and restored from Trash with its items: " + source.RootPath + " -> " + full)
                    {
                        Arguments = [full, source.RootPath],
                    });
                }

                if (string.Equals(PathKey.From(source.RootPath), key, StringComparison.Ordinal))
                {
                    return back;
                }

                PointAt(c, tx, source, full, key);
                c.Execute(tx, """
                    UPDATE Sources SET volume_serial = $serial, root_file_id = $fid, volume_guid = $guid, file_system = $fs, resolved_key = $resolved,
                        mount_point = coalesce($mount, mount_point)
                    WHERE id = $id
                    """,
                    ("$serial", identity.VolumeSerial is { } s ? unchecked((long)s) : null), ("$fid", identity.RootFileId),
                    ("$guid", identity.VolumeGuid), ("$fs", identity.FileSystem), ("$resolved", identity.ResolvedKey),
                    ("$mount", mountPoint), ("$id", sourceId.ToDb()));
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.relocated",
                    (automatic ? "Folder found under another path and re-associated (same drive, verified): " : "Folder moved to another path by the user: ")
                    + source.RootPath + " -> " + full)
                {
                    Arguments = [source.RootPath, full, automatic ? "auto" : "user"],
                });
                return back;
            },
            cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Source {Id} relocated ({How})", sourceId, automatic ? "verified identity" : "user decision");
        return back;
    }

    /// <summary>
    /// Points <paramref name="source"/> at <paramref name="full"/> inside the caller's transaction (safety re-audit SR-02).
    /// <list type="bullet">
    /// <item>A rewrite still pending from an earlier relocation is completed first, so rows already rewritten to the current root are
    /// not stranded below a root that is no longer the source's.</item>
    /// <item>When the old and the new root overlap (the folder now lives in its own subfolder, or in its parent), the batch rewrite
    /// cannot tell a rewritten row from one still to do — every rewritten key stays inside the old root's key range — so the paths are
    /// rewritten here, all at once, each row exactly once. Otherwise the scan rewrites them in batches (<see cref="RelocateBatchAsync"/>).</item>
    /// </list>
    /// </summary>
    private void PointAt(SqliteConnection c, SqliteTransaction tx, Source source, string full, string key)
    {
        if (source.RelocatingFrom is { } pending)
        {
            CompleteRewrite(c, tx, source.Id, pending, source.RootPath);
        }

        var fromPath = source.RootPath;
        var overlapping = PathPolicy.Overlaps(PathKey.From(fromPath), key);
        c.Execute(tx, """
            UPDATE Sources SET root_path = $root, root_key = $key, relocating_from = $from, relocating_from_key = $fromKey, candidate_path = NULL
            WHERE id = $id
            """,
            ("$root", full), ("$key", key), ("$from", overlapping ? null : fromPath), ("$fromKey", overlapping ? null : PathKey.From(fromPath)),
            ("$id", source.Id.ToDb()));
        if (overlapping)
        {
            var rewritten = RewriteAllOnce(c, tx, source.Id, fromPath, full);
            _logger.LogInformation("Source {Id} relocated into an overlapping folder; {Count} path(s) rewritten at once", source.Id, rewritten);
            ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.relocationcompleted",
                "Catalogued paths now use the folder's new location: " + full)
            {
                Arguments = [fromPath, full],
            });
        }
    }

    /// <summary>Finishes rewriting every path below <paramref name="fromPath"/> to <paramref name="toPath"/> in this transaction.</summary>
    private void CompleteRewrite(SqliteConnection c, SqliteTransaction tx, Guid sourceId, string fromPath, string toPath)
    {
        if (PathPolicy.Overlaps(PathKey.From(fromPath), PathKey.From(toPath)))
        {
            RewriteAllOnce(c, tx, sourceId, fromPath, toPath);
        }
        else
        {
            // Disjoint roots: a rewritten row leaves the old key range, so this ends.
            while (RewriteBatch(c, tx, sourceId, fromPath, toPath, RelocationBatchSize) > 0)
            {
            }
        }

        c.Execute(tx, "UPDATE Sources SET relocating_from = NULL, relocating_from_key = NULL WHERE id = $id", ("$id", sourceId.ToDb()));
    }

    public Task<int> RelocateBatchAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                if (source.RelocatingFrom is not { } fromPath)
                {
                    return 0;
                }

                // SR-02: a pending rewrite between overlapping roots (left by an earlier build) would never end in batches.
                var overlapping = PathPolicy.Overlaps(PathKey.From(fromPath), PathKey.From(source.RootPath));
                var count = overlapping
                    ? RewriteAllOnce(c, tx, sourceId, fromPath, source.RootPath)
                    : RewriteBatch(c, tx, sourceId, fromPath, source.RootPath, limit);
                if (count == 0 || overlapping)
                {
                    c.Execute(tx, "UPDATE Sources SET relocating_from = NULL, relocating_from_key = NULL WHERE id = $id", ("$id", sourceId.ToDb()));
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.relocationcompleted",
                        "Catalogued paths now use the folder's new location: " + source.RootPath)
                    {
                        Arguments = [fromPath, source.RootPath],
                    });
                }

                return count;
            },
            cancellationToken);
    }

    private readonly record struct PathRewrite(string OldKey, string OldPrefix, string NewKey, string NewPrefix, string NewPathPrefix, string Hi)
    {
        public static PathRewrite Of(string fromPath, string toPath)
        {
            var oldKey = PathKey.From(fromPath);
            var newKey = PathKey.From(toPath);
            var oldPrefix = oldKey.EndsWith('\\') ? oldKey : oldKey + "\\";
            var newPrefix = newKey.EndsWith('\\') ? newKey : newKey + "\\";
            var newPathPrefix = Path.TrimEndingDirectorySeparator(toPath) + "\\";
            if (newPathPrefix.EndsWith(@":\\", StringComparison.Ordinal))
            {
                newPathPrefix = newPathPrefix[..^1];
            }

            return new PathRewrite(oldKey, oldPrefix, newKey, newPrefix, newPathPrefix, oldPrefix[..^1] + "]"); // ']' follows '\': [lo, hi) is every key below the old root
        }
    }

    /// <summary>Rewrites up to <paramref name="limit"/> rows still below the old root (disjoint roots only: rewritten rows leave the range).</summary>
    private int RewriteBatch(SqliteConnection c, SqliteTransaction tx, Guid sourceId, string fromPath, string toPath, int limit)
    {
        var map = PathRewrite.Of(fromPath, toPath);
        var rows = ReadRows(c, tx, """
            SELECT id, item_id, path, path_key, dir_key FROM FileLocations
            WHERE source_id = $s AND kind = 2 AND path_key >= $lo AND path_key < $hi AND (seen_scan IS NULL OR seen_scan <> -1) LIMIT $n
            """, ("$s", sourceId.ToDb()), ("$lo", map.OldPrefix), ("$hi", map.Hi), ("$n", limit));
        RewriteRows(c, tx, rows, map);
        return rows.Count;
    }

    /// <summary>
    /// SR-02: rewrites every row below the old root exactly once, from a snapshot of those rows taken before the first change. When the
    /// new root is inside the old one every key grows, so the longest keys move first (each target key is then free unless a genuinely
    /// different location holds it); when it contains the old one every key shrinks, so the shortest move first.
    /// </summary>
    private int RewriteAllOnce(SqliteConnection c, SqliteTransaction tx, Guid sourceId, string fromPath, string toPath)
    {
        var map = PathRewrite.Of(fromPath, toPath);
        var growing = map.NewKey.Length > map.OldKey.Length;
        c.Execute(tx, "DROP TABLE IF EXISTS temp.RelocationSnapshot");
        c.Execute(tx, "CREATE TEMP TABLE RelocationSnapshot (id TEXT PRIMARY KEY, len INTEGER NOT NULL)");
        c.Execute(tx, """
            INSERT INTO temp.RelocationSnapshot (id, len)
            SELECT id, length(path_key) FROM FileLocations
            WHERE source_id = $s AND kind = 2 AND path_key >= $lo AND path_key < $hi AND (seen_scan IS NULL OR seen_scan <> -1)
            """, ("$s", sourceId.ToDb()), ("$lo", map.OldPrefix), ("$hi", map.Hi));
        c.Execute(tx, "CREATE INDEX temp.RelocationSnapshotOrder ON RelocationSnapshot (len, id)");
        var total = 0;
        try
        {
            while (true)
            {
                var rows = ReadRows(c, tx, $"""
                    SELECT l.id, l.item_id, l.path, l.path_key, l.dir_key FROM temp.RelocationSnapshot r JOIN FileLocations l ON l.id = r.id
                    ORDER BY r.len {(growing ? "DESC" : "ASC")}, r.id LIMIT $n
                    """, ("$n", RelocationBatchSize));
                if (rows.Count == 0)
                {
                    return total;
                }

                RewriteRows(c, tx, rows, map);
                c.Execute(tx, "DELETE FROM temp.RelocationSnapshot WHERE id IN (SELECT value FROM json_each($ids))",
                    ("$ids", JsonSerializer.Serialize(rows.Select(r => r.Id))));
                total += rows.Count;
            }
        }
        finally
        {
            c.Execute(tx, "DROP TABLE IF EXISTS temp.RelocationSnapshot");
        }
    }

    private static List<(string Id, string Item, string Path, string Key, string? Dir)> ReadRows(SqliteConnection c, SqliteTransaction tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var rows = new List<(string Id, string Item, string Path, string Key, string? Dir)>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetNullableString(4)));
        }

        return rows;
    }

    private void RewriteRows(SqliteConnection c, SqliteTransaction tx, List<(string Id, string Item, string Path, string Key, string? Dir)> rows, PathRewrite map)
    {
        var items = new HashSet<Guid>();
        foreach (var row in rows)
        {
            var tail = row.Key[map.OldPrefix.Length..];
            var pathTail = row.Path.Length > map.OldPrefix.Length ? row.Path[map.OldPrefix.Length..] : tail;
            var dir = row.Dir is null ? null
                : string.Equals(row.Dir, map.OldKey, StringComparison.Ordinal) || row.Dir.Length < map.OldPrefix.Length ? map.NewKey
                : map.NewPrefix + row.Dir[map.OldPrefix.Length..];
            try
            {
                c.Execute(tx, "UPDATE FileLocations SET path = $p, path_key = $k, dir_key = $d WHERE id = $id",
                    ("$p", map.NewPathPrefix + pathTail), ("$k", map.NewPrefix + tail), ("$d", dir), ("$id", row.Id));
                items.Add(row.Item.ToGuid());
            }
            catch (SqliteException ex) when (ex.IsUniqueViolation())
            {
                // The new path is already catalogued by another location: this one keeps its old path and is marked
                // "not seen" (seen_scan = -1), so the batch loop skips it and the next complete scan reports it Missing.
                // Its item and metadata are kept; two items are never merged.
                c.Execute(tx, "UPDATE FileLocations SET availability = CASE WHEN availability = 5 THEN 5 ELSE 3 END, seen_scan = -1 WHERE id = $id",
                    ("$id", row.Id));
                items.Add(row.Item.ToGuid());
                _logger.LogWarning("A relocated path is already catalogued; the location keeps its old path");
            }
        }

        foreach (var item in items)
        {
            SearchIndexWriter.Reindex(c, tx, item, _clock);
            CatalogWriter.RefreshDerivedState(c, tx, item);
        }
    }

    public Task BeginRemovalAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                if (source.IsRemoved)
                {
                    return;
                }

                c.Execute(tx, "UPDATE Sources SET storage_state = 7, removed_utc = $t, candidate_path = NULL WHERE id = $id",
                    ("$t", _clock.UtcNow.ToDb()), ("$id", sourceId.ToDb()));
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.removedwithitems",
                    "Folder removed from ArchiveX; its catalogued items go to Trash (files untouched): " + source.RootPath)
                {
                    Arguments = [source.RootPath],
                });
            },
            cancellationToken);

    public Task<int> ReviveRemovedAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                if (!source.IsRemoved)
                {
                    return 0;
                }

                // Two listed registrations must never share files. A removed folder's paths are reserved while it is removed (see
                // RegisterAsync), so this only refuses when another folder was re-pointed over it (relocation); the message says which.
                foreach (var row in ReadRegistrations(c, tx).Where(r => r.Id != sourceId && r.State != SourceState.Removed))
                {
                    var sameFolder = row.Identity.VolumeSerial is { } serial && source.Identity.VolumeSerial is { } own && StorageIdentities.SameSerial(serial, own)
                        && row.Identity.RootFileId is { } rid && string.Equals(rid, source.Identity.RootFileId, StringComparison.OrdinalIgnoreCase);
                    if (sameFolder || LibrarySettings.Overlaps(source.RootPath, row.RootPath))
                    {
                        throw new CatalogConflictException(
                            $"The removed folder '{source.RootPath}' overlaps the registered folder '{row.RootPath}', so its items stay in Trash. "
                            + "Remove that folder from ArchiveX (or point it elsewhere) first.");
                    }
                }

                // State Unknown until the check that follows records what is at the path now (Available, FolderMissing, Offline, …).
                c.Execute(tx, "UPDATE Sources SET storage_state = 0, is_enabled = 1, state_detail = NULL, candidate_path = NULL WHERE id = $id",
                    ("$id", sourceId.ToDb()));
                var back = BringBackRemovedItems(c, tx, sourceId, _clock.UtcNow);
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.restored",
                    "Removed folder restored from Trash with its items; it is checked now and can be located if it has moved: " + source.RootPath)
                {
                    Arguments = [source.RootPath],
                });
                _logger.LogInformation("Removed folder restored from Trash; {Count} item(s) back", back);
                return back;
            },
            cancellationToken);

    public Task<int> RemoveBatchAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                if (!source.IsRemoved)
                {
                    throw new CatalogConflictException("The folder is not being removed.");
                }

                var now = _clock.UtcNow.ToDb();
                return c.Execute(tx, """
                    UPDATE LibraryItems SET trashed_utc = $now, modified_utc = $now
                    WHERE id IN (
                        SELECT DISTINCT l.item_id FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                        WHERE l.source_id = $s AND l.kind = 2 AND i.trashed_utc IS NULL
                          AND NOT EXISTS (SELECT 1 FROM FileLocations o WHERE o.item_id = l.item_id AND o.excluded_by IS NULL AND (o.source_id IS NULL OR o.source_id <> $s))
                        LIMIT $n)
                    """, ("$now", now), ("$s", sourceId.ToDb()), ("$n", limit));
            },
            cancellationToken);
    }

    public Task<SourceRemovalPreview> PreviewRemovalAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, """
                    SELECT
                      count(*) FILTER (WHERE i.trashed_utc IS NULL AND NOT x.other),
                      count(*) FILTER (WHERE i.trashed_utc IS NULL AND x.other),
                      count(*) FILTER (WHERE i.trashed_utc IS NOT NULL)
                    FROM (SELECT DISTINCT l.item_id,
                                 EXISTS (SELECT 1 FROM FileLocations o WHERE o.item_id = l.item_id AND o.excluded_by IS NULL AND (o.source_id IS NULL OR o.source_id <> $s)) AS other
                          FROM FileLocations l WHERE l.source_id = $s AND l.kind = 2) x
                    JOIN LibraryItems i ON i.id = x.item_id
                    """, ("$s", sourceId.ToDb()));
                using var r = command.ExecuteReader();
                r.Read();
                return new SourceRemovalPreview(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
            },
            cancellationToken);
}
