using System.Text.Json;
using ArchiveX.Application.Abstractions;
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

/// <summary>Registered referenced folders and the persistence side of folder scans.</summary>
public sealed partial class SqliteSourceService : ISourceService, ISourceCatalog
{
    public const int MaxExclusions = 200;
    public const int MaxExclusionLength = 260;

    private const string SourceColumns =
        "s.id, s.root_path, s.display_name, s.is_enabled, s.availability, s.added_utc, s.last_scan_utc, " +
        "s.storage_state, s.storage_class, s.volume_serial, s.root_file_id, s.volume_guid, s.file_system, s.resolved_key, s.mount_point, " +
        "s.state_detail, s.checked_utc, s.total_bytes, s.free_bytes, s.is_read_only, s.candidate_path, s.relocating_from";

    private const int SourceColumnCount = 22;

    private const string KnownColumns = "l.id, l.item_id, l.path, l.size_bytes, l.last_write_utc, l.availability, l.file_id, l.volume_serial";

    private readonly SqliteExecutor _db;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly IStorageInspector _inspector;
    private readonly ILogger<SqliteSourceService> _logger;

    private readonly PathProtection _protection;

    public SqliteSourceService(SqliteExecutor db, IAppPaths paths, IClock clock, IStorageInspector inspector, ILogger<SqliteSourceService> logger,
        PathProtection protection)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _protection = protection ?? throw new ArgumentNullException(nameof(protection));
    }

    // ------------------------------------------------------------------ ISourceService

    /// <summary>
    /// Registers a folder. Phase 15 (ADR-107, ADR-109): the folder is probed first (bounded by its storage-class timeout, so an
    /// unreachable share cannot block), its identity is recorded, and it is refused when it is the same place as — or inside, or
    /// around — a registered folder under <em>any</em> spelling: as written, as Windows resolves it now (<c>subst</c>, mapped
    /// drives, junctions), as the other folder resolved when it was last reachable, or by volume serial and folder file IDs (a
    /// UNC path to a local folder, a volume mounted at two places). Adding the path of a folder removed with its items brings that
    /// folder back instead of creating a second one.
    /// </summary>
    public async Task<Source> RegisterAsync(string rootPath, string? displayName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var trimmed = rootPath.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException("The folder path must be absolute.", nameof(rootPath));
        }

        var check = PathPolicy.Check(trimmed);
        if (!check.IsValid)
        {
            throw new ArgumentException(PathPolicy.Describe(check, "folder path"), nameof(rootPath));
        }

        var full = check.FullPath!;
        var probe = await _inspector.ProbeAsync(full, cancellationToken).ConfigureAwait(false);
        switch (probe.Reachability)
        {
            case StorageReachability.Reachable:
                break;
            case StorageReachability.AccessDenied:
                throw new ArgumentException($"Access to the folder '{full}' is denied.", nameof(rootPath));
            case StorageReachability.TimedOut:
                throw new IOException($"The folder '{full}' did not answer in time. Check the drive or network connection and try again.");
            case StorageReachability.Unreachable:
                throw new IOException($"The folder '{full}' cannot be reached ({probe.Detail}).");
            default:
                throw new ArgumentException($"The folder '{full}' does not exist.", nameof(rootPath));
        }

        var key = PathKey.From(full);
        var name = string.IsNullOrWhiteSpace(displayName)
            ? (Path.GetFileName(full.TrimEnd('\\')) is { Length: > 0 } n ? n : full)
            : displayName.Trim();
        var newChain = await _inspector.GetFolderChainAsync(full, cancellationToken).ConfigureAwait(false);
        var existing = await ListRegistrationsAsync(cancellationToken).ConfigureAwait(false);
        var reverse = await ChainsOfSameVolumeAsync(existing, probe.Identity, key, cancellationToken).ConfigureAwait(false);

        return await _db.WriteAsync(
            (c, tx) =>
            {
                // ADR-165: a folder that contains ArchiveX's own folders is allowed (they are always left out); one inside them is not.
                if (_protection.Classify(full, LibrarySettings.VaultRoot(c, tx, _paths)) == ProtectionKind.Owned)
                {
                    throw new CatalogConflictException("The folder is inside ArchiveX's own data or managed vault and cannot be indexed.");
                }

                Registration? revived = null;
                Registration? adopted = null;
                foreach (var row in ReadRegistrations(c, tx))
                {
                    if (row.State == SourceState.Removed && string.Equals(row.RootKey, key, StringComparison.Ordinal)
                        && StorageIdentities.Compare(row.Identity, probe.Identity) is IdentityMatch.Verified or IdentityMatch.NotRecorded)
                    {
                        revived = row;
                        continue;
                    }

                    // Check #2 final re-audit (RA-01): the removed folder itself under a new path — renamed or moved on its drive, or its
                    // drive under another letter. Same volume serial and same folder file id (Verified, never merely "not recorded"): the
                    // removed registration is adopted and re-pointed, so its items come back with their tags and collections.
                    // Safety re-audit SR-01: a volume that reports no folder id cannot prove which folder this is, so nothing is adopted
                    // without both folder ids; the user can still bring the removed folder here with Locate folder (asks, default Cancel).
                    if (row.State == SourceState.Removed && adopted is null
                        && StorageIdentities.ProvesSameFolder(row.Identity, probe.Identity))
                    {
                        adopted = row;
                        continue;
                    }

                    if (Overlap(row, full, key, probe.Identity, newChain, reverse.GetValueOrDefault(row.Id)) is { } reason)
                    {
                        throw new CatalogConflictException(row.State == SourceState.Removed
                            ? $"The folder overlaps the removed folder '{row.RootPath}' ({reason}); its items are in ArchiveX Trash. "
                              + "To bring that folder back, select its items in ArchiveX Trash and choose Restore, or Locate folder if it has moved. "
                              + "Otherwise choose a folder that neither contains it nor lies inside it."
                            : $"The folder overlaps the registered folder '{row.RootPath}' ({reason}).");
                    }
                }

                var now = _clock.UtcNow;
                Guid id;
                if (revived is not null)
                {
                    id = revived.Id;
                    c.Execute(tx, """
                        UPDATE Sources SET storage_state = 1, is_enabled = 1, state_detail = NULL, candidate_path = NULL
                        WHERE id = $id
                        """, ("$id", id.ToDb()));
                    var back = BringBackRemovedItems(c, tx, id, now);
                    _logger.LogInformation("Removed folder added again; {Count} item(s) brought back from Trash", back);
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.restored",
                        "Removed folder added again; its items are back from Trash: " + full)
                    {
                        Arguments = [full],
                    });
                }
                else if (adopted is not null)
                {
                    // RA-01: re-pointed like a relocation (ADR-109): catalogued paths below the old root are rewritten (by the next scan,
                    // or here at once when the roots overlap, SR-02), so locations keep their ids and items their metadata.
                    id = adopted.Id;
                    var adoptedSource = GetSource(c, tx, id)!;
                    var oldRoot = adoptedSource.RootPath;
                    PointAt(c, tx, adoptedSource, full, key);
                    c.Execute(tx, "UPDATE Sources SET storage_state = 1, is_enabled = 1, state_detail = NULL, candidate_path = NULL WHERE id = $id",
                        ("$id", id.ToDb()));
                    var back = BringBackRemovedItems(c, tx, id, now);
                    _logger.LogInformation("Removed folder added again under a new path (identity verified); {Count} item(s) brought back from Trash", back);
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.restored",
                        "Removed folder added again under its new path (same drive and folder, verified); its items are back from Trash: " + oldRoot + " -> " + full)
                    {
                        Arguments = [full, oldRoot],
                    });
                }
                else
                {
                    id = Guid.CreateVersion7();
                    c.Execute(tx, """
                        INSERT INTO Sources (id, root_path, root_key, display_name, is_enabled, availability, added_utc, storage_state, default_exclusions)
                        VALUES ($id, $root, $key, $name, 1, $a, $t, 1, $d)
                        """,
                        ("$id", id.ToDb()), ("$root", full), ("$key", key), ("$name", name),
                        ("$a", (int)AvailabilityStatus.Available), ("$t", now.ToDb()), ("$d", (int)SystemExclusions.All));
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.registered",
                        "Folder registered for referenced indexing: " + full)
                    {
                        Arguments = [full],
                    });
                }

                WriteFacts(c, tx, id, SourceState.Available, probe.Identity, probe.Facts, null, null, now);
                _logger.LogInformation("Source registered ({Class}, {FileSystem})", probe.Facts.Class, probe.Facts.FileSystem);
                return GetSource(c, tx, id)!;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// CHECK2-001 / RA-01: brings back exactly the items the removal of source <paramref name="id"/> trashed — trashed at or after the
    /// removal, with every copy in this folder; items trashed for another reason before the removal stay in Trash — and clears the
    /// removal time. Returns how many came back.
    /// </summary>
    private static int BringBackRemovedItems(SqliteConnection c, SqliteTransaction tx, Guid id, DateTimeOffset now)
    {
        var removedUtc = c.Scalar<long?>(tx, "SELECT removed_utc FROM Sources WHERE id = $id", ("$id", id.ToDb()));
        c.Execute(tx, "UPDATE Sources SET removed_utc = NULL WHERE id = $id", ("$id", id.ToDb()));
        return c.Execute(tx, """
            UPDATE LibraryItems SET trashed_utc = NULL, modified_utc = $now
            WHERE trashed_utc IS NOT NULL AND trashed_utc >= $removed AND exclusion_trashed = 0
              AND id IN (SELECT l.item_id FROM FileLocations l WHERE l.source_id = $id AND l.kind = 2)
              AND NOT EXISTS (SELECT 1 FROM FileLocations o WHERE o.item_id = LibraryItems.id AND (o.source_id IS NULL OR o.source_id <> $id))
            """, ("$now", now.ToDb()), ("$removed", removedUtc ?? long.MaxValue), ("$id", id.ToDb()));
    }

    public Task<Source?> GetAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => GetSource(c, null, sourceId), cancellationToken);

    public Task<IReadOnlyList<SourceSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<SourceSummary>>(
            c =>
            {
                var list = new List<SourceSummary>();
                using var command = c.Command(null, $"""
                    SELECT {SourceColumns},
                           (SELECT count(*) FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                             WHERE l.source_id = s.id AND i.trashed_utc IS NULL),
                           (SELECT coalesce(sum(l.size_bytes), 0) FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                             WHERE l.source_id = s.id AND i.trashed_utc IS NULL)
                    FROM Sources s WHERE s.storage_state <> 7 ORDER BY upper(s.display_name), s.id
                    """);
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new SourceSummary(ReadSource(r), r.GetInt64(SourceColumnCount), r.GetInt64(SourceColumnCount + 1)));
                }

                return list;
            },
            cancellationToken);

    public Task<IReadOnlyList<Source>> ListSourcesAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<Source>>(
            c =>
            {
                var list = new List<Source>();
                using var command = c.Command(null, $"SELECT {SourceColumns} FROM Sources s WHERE s.storage_state <> 7 ORDER BY upper(s.display_name), s.id");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadSource(r));
                }

                return list;
            },
            cancellationToken);

    public Task<IReadOnlyList<string>> GetExclusionsAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<string>>(c => ReadExclusions(c, null, sourceId), cancellationToken);

    public Task SetExclusionsAsync(Guid sourceId, IReadOnlyList<string> patterns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var normalized = patterns.Select(p => p?.Trim() ?? string.Empty).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (normalized.Length > MaxExclusions || normalized.Any(p => p.Length > MaxExclusionLength || p.IndexOfAny(['\\', '/', ':']) >= 0))
        {
            throw new ArgumentException($"Exclusions are file or folder names (no paths), at most {MaxExclusions} patterns.", nameof(patterns));
        }

        return _db.WriteAsync(
            (c, tx) => RequireChanged(c.Execute(tx, "UPDATE Sources SET exclusions_json = $j WHERE id = $id",
                ("$j", normalized.Length == 0 ? null : JsonSerializer.Serialize(normalized)), ("$id", sourceId.ToDb())), sourceId),
            cancellationToken);
    }

    public Task RemoveAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var source = GetSource(c, tx, sourceId) ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                var locations = c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE source_id = $id", ("$id", sourceId.ToDb()));
                if (locations > 0)
                {
                    throw new CatalogConflictException(
                        $"{locations} catalogued file(s) belong to this folder. Remove the folder with its items (they go to Trash) instead; files on disk are never deleted.");
                }

                c.Execute(tx, "DELETE FROM Sources WHERE id = $id", ("$id", sourceId.ToDb()));
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.removed",
                    "Folder unregistered (files untouched): " + source.RootPath)
                {
                    Arguments = [source.RootPath],
                });
            },
            cancellationToken);

    // ------------------------------------------------------------------ ISourceCatalog

    public Task<ScanSession> BeginScanAsync(Guid sourceId, long? resumeScanNumber = null, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var current = c.Scalar<long?>(tx, "SELECT scan_number FROM Sources WHERE id = $id", ("$id", sourceId.ToDb()))
                    ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                var resumed = resumeScanNumber is { } resume && resume == current && current > 0;
                if (!resumed)
                {
                    c.Execute(tx, "UPDATE Sources SET scan_number = scan_number + 1 WHERE id = $id", ("$id", sourceId.ToDb()));
                    current++;
                }

                var source = GetSource(c, tx, sourceId)!;
                var hadLocations = c.Scalar<long>(tx, "SELECT EXISTS (SELECT 1 FROM FileLocations WHERE source_id = $id)", ("$id", sourceId.ToDb())) > 0;

                return new ScanSession(sourceId, source.RootPath, current, ReadExclusions(c, tx, sourceId), hadLocations)
                {
                    Identity = source.Identity,
                    RelocatingFrom = source.RelocatingFrom,
                    Resumed = resumed,
                    State = source.State,
                    Settings = ReadSettings(c, tx, sourceId),
                    ReservedPathKeys = ReadReservedPathKeys(c, tx),
                };
            },
            cancellationToken);

    public Task<IReadOnlyList<KnownLocation>> GetKnownInDirectoryAsync(Guid sourceId, string directory, CancellationToken cancellationToken = default)
    {
        var dirKey = PathKey.From(directory);
        return _db.ReadAsync<IReadOnlyList<KnownLocation>>(
            c => ReadKnown(c, null,
                $"SELECT {KnownColumns} FROM FileLocations l WHERE l.source_id = $s AND l.kind = 2 AND l.dir_key = $d",
                ("$s", sourceId.ToDb()), ("$d", dirKey)),
            cancellationToken);
    }

    public Task<ScanBatchResult> ApplyScanBatchAsync(ScanSession session, ScanBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(batch);
        long? serial = session.Identity.VolumeSerial is { } v ? unchecked((long)v) : null;
        return _db.WriteAsync(
            (c, tx) =>
            {
                var now = _clock.UtcNow.ToDb();
                var added = 0;
                var skipped = 0;
                var touchedItems = new HashSet<Guid>();

                foreach (var file in batch.NewFiles)
                {
                    var ok = InSavepoint(c, tx, () => CatalogWriter.AddItem(c, tx, _clock,
                        new NewLibraryItem(Path.GetFileName(file.Path), file.SizeBytes),
                        new NewReferencedLocation(file.Path, file.SizeBytes)
                        {
                            SourceId = session.SourceId,
                            LastWriteUtc = file.LastWriteUtc,
                            FileId = file.FileId,
                            VolumeSerial = file.FileId is null ? null : serial,
                        },
                        session.ScanNumber));
                    if (ok)
                    {
                        added++;
                    }
                    else
                    {
                        skipped++;
                    }
                }

                foreach (var change in batch.Changed)
                {
                    var itemId = ItemOf(c, tx, change.LocationId);
                    c.Execute(tx, """
                        UPDATE FileLocations SET size_bytes = $size, last_write_utc = $lw, availability = 1, last_seen_utc = $now, seen_scan = $scan,
                            file_id = coalesce($fid, file_id), volume_serial = CASE WHEN $fid IS NULL THEN volume_serial ELSE $vs END
                        WHERE id = $id
                        """,
                        ("$size", change.File.SizeBytes), ("$lw", change.File.LastWriteUtc.ToDb()), ("$now", now),
                        ("$scan", session.ScanNumber), ("$fid", change.File.FileId), ("$vs", serial), ("$id", change.LocationId.ToDb()));
                    // A changed referenced file invalidates the content hash of referenced-only items.
                    c.Execute(tx, """
                        UPDATE LibraryItems SET size_bytes = $size, modified_utc = $now,
                            content_hash = CASE WHEN storage_presence = 2 THEN NULL ELSE content_hash END
                        WHERE id = $item
                        """,
                        ("$size", change.File.SizeBytes), ("$now", now), ("$item", itemId.ToDb()));
                    touchedItems.Add(itemId);
                }

                foreach (var move in batch.Moved)
                {
                    var itemId = ItemOf(c, tx, move.LocationId);
                    var oldPath = c.Scalar<string>(tx, "SELECT path FROM FileLocations WHERE id = $id", ("$id", move.LocationId.ToDb()));
                    var ok = InSavepoint(c, tx, () =>
                    {
                        c.Execute(tx, """
                            UPDATE FileLocations SET path = $path, path_key = $key, dir_key = $dir, size_bytes = $size, last_write_utc = $lw,
                                availability = 1, last_seen_utc = $now, seen_scan = $scan,
                                file_id = coalesce($fid, file_id), volume_serial = CASE WHEN $fid IS NULL THEN volume_serial ELSE $vs END
                            WHERE id = $id
                            """,
                            ("$path", move.File.Path), ("$key", PathKey.From(move.File.Path)), ("$dir", CatalogWriter.DirectoryKey(move.File.Path)),
                            ("$size", move.File.SizeBytes), ("$lw", move.File.LastWriteUtc.ToDb()), ("$now", now),
                            ("$scan", session.ScanNumber), ("$fid", move.File.FileId), ("$vs", serial), ("$id", move.LocationId.ToDb()));
                        ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Scan, ActivityResult.Info, "item.moved",
                            $"File moved or renamed: {oldPath} -> {move.File.Path}")
                        {
                            ItemId = itemId,
                            Arguments = [oldPath ?? string.Empty, move.File.Path],
                        });
                        return true;
                    });
                    if (ok)
                    {
                        touchedItems.Add(itemId);
                        SearchIndexWriter.Reindex(c, tx, itemId, _clock);
                    }
                    else
                    {
                        skipped++;
                    }
                }

                foreach (var seen in batch.Seen)
                {
                    c.Execute(tx, "UPDATE FileLocations SET seen_scan = $scan, last_seen_utc = $now WHERE id = $id",
                        ("$scan", session.ScanNumber), ("$now", now), ("$id", seen.ToDb()));
                }

                foreach (var learned in batch.FileIds)
                {
                    c.Execute(tx, "UPDATE FileLocations SET file_id = $fid, volume_serial = $vs WHERE id = $id",
                        ("$fid", learned.FileId), ("$vs", serial), ("$id", learned.LocationId.ToDb()));
                }

                foreach (var status in batch.StatusChanges)
                {
                    c.Execute(tx, "UPDATE FileLocations SET availability = $a WHERE id = $id",
                        ("$a", (int)status.Status), ("$id", status.LocationId.ToDb()));
                    touchedItems.Add(ItemOf(c, tx, status.LocationId));
                }

                foreach (var itemId in touchedItems)
                {
                    CatalogWriter.RefreshDerivedState(c, tx, itemId);
                }

                return new ScanBatchResult(added, skipped);
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<KnownLocation>> GetUnseenAsync(ScanSession session, Guid? afterLocationId, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.ReadAsync<IReadOnlyList<KnownLocation>>(
            c => ReadKnown(c, null, $"""
                SELECT {KnownColumns} FROM FileLocations l
                WHERE l.source_id = $s AND l.kind = 2 AND l.excluded_by IS NULL AND (l.seen_scan IS NULL OR l.seen_scan < $n) AND ($after IS NULL OR l.id > $after)
                      AND EXISTS (SELECT 1 FROM Sources c WHERE c.id = $s AND c.scan_number = $n)
                ORDER BY l.id LIMIT $limit
                """,
                ("$s", session.SourceId.ToDb()), ("$n", session.ScanNumber), ("$after", afterLocationId?.ToDb()), ("$limit", limit)),
            cancellationToken);
    }

    /// <summary>
    /// Phase 15: in short batches (each its own transaction, so other writers are never blocked for long) with a set-based refresh of
    /// the items' derived availability. Deleted locations are never touched.
    /// </summary>
    public async Task<int> MarkAllAsync(Guid sourceId, AvailabilityStatus status, CancellationToken cancellationToken = default)
    {
        AvailabilityStatus[] from = [.. Enum.GetValues<AvailabilityStatus>().Where(a => a != status && a != AvailabilityStatus.Deleted)];
        return (int)await SetLocationAvailabilityAsync(sourceId, from, status, cancellationToken).ConfigureAwait(false);
    }

    public Task CompleteScanAsync(Guid sourceId, AvailabilityStatus availability, DateTimeOffset? scannedUtc, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => RequireChanged(c.Execute(tx,
                "UPDATE Sources SET availability = $a, last_scan_utc = coalesce($t, last_scan_utc) WHERE id = $id",
                ("$a", (int)availability), ("$t", scannedUtc?.ToDb()), ("$id", sourceId.ToDb())), sourceId),
            cancellationToken);

    // ------------------------------------------------------------------ helpers

    /// <summary>Runs one operation in a savepoint; a catalog conflict rolls back only that operation.</summary>
    private bool InSavepoint<T>(SqliteConnection c, SqliteTransaction tx, Func<T> work)
    {
        c.Execute(tx, "SAVEPOINT scan_op");
        try
        {
            work();
            c.Execute(tx, "RELEASE scan_op");
            return true;
        }
        catch (Exception ex) when (ex is CatalogConflictException or SqliteException { SqliteErrorCode: 19 } or ArgumentException)
        {
            c.Execute(tx, "ROLLBACK TO scan_op");
            c.Execute(tx, "RELEASE scan_op");
            _logger.LogWarning(ex, "Scan operation skipped");
            return false;
        }
    }

    private static Guid ItemOf(SqliteConnection c, SqliteTransaction tx, Guid locationId) =>
        (c.Scalar<string>(tx, "SELECT item_id FROM FileLocations WHERE id = $id", ("$id", locationId.ToDb()))
            ?? throw new CatalogNotFoundException($"Location {locationId} does not exist.")).ToGuid();

    private static Source? GetSource(SqliteConnection c, SqliteTransaction? tx, Guid id)
    {
        using var command = c.Command(tx, $"SELECT {SourceColumns} FROM Sources s WHERE s.id = $id", ("$id", id.ToDb()));
        using var r = command.ExecuteReader();
        return r.Read() ? ReadSource(r) : null;
    }

    private static Source ReadSource(SqliteDataReader r) => new()
    {
        Id = r.GetString(0).ToGuid(),
        RootPath = r.GetString(1),
        DisplayName = r.GetString(2),
        IsEnabled = r.GetInt64(3) == 1,
        Availability = (AvailabilityStatus)r.GetInt32(4),
        AddedUtc = r.GetInt64(5).ToTime(),
        LastScanUtc = r.GetNullableInt64(6)?.ToTime(),
        State = (SourceState)r.GetInt32(7),
        StorageClass = (StorageClass)r.GetInt32(8),
        Identity = new StorageIdentity
        {
            VolumeSerial = r.GetNullableInt64(9) is { } serial ? unchecked((ulong)serial) : null,
            RootFileId = r.GetNullableString(10),
            VolumeGuid = r.GetNullableString(11),
            FileSystem = r.GetNullableString(12),
            ResolvedKey = r.GetNullableString(13),
        },
        MountPoint = r.GetNullableString(14),
        StateDetail = r.GetNullableString(15),
        CheckedUtc = r.GetNullableInt64(16)?.ToTime(),
        TotalBytes = r.GetNullableInt64(17),
        FreeBytes = r.GetNullableInt64(18),
        IsReadOnly = r.GetNullableInt64(19) is { } ro ? ro == 1 : null,
        CandidatePath = r.GetNullableString(20),
        RelocatingFrom = r.GetNullableString(21),
    };

    /// <summary>CHECK2-004: source and destination path keys of started, unfinished rows of approved file operations.</summary>
    private static HashSet<string> ReadReservedPathKeys(SqliteConnection c, SqliteTransaction? tx)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        using var command = c.Command(tx, """
            SELECT i.source_path, i.destination_path FROM FileOperationItems i JOIN FileOperations o ON o.id = i.operation_id
            WHERE o.state = 1 AND i.outcome = 0 AND i.step > 0
            """);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            for (var column = 0; column < 2; column++)
            {
                if (!r.IsDBNull(column))
                {
                    keys.Add(PathKey.From(r.GetString(column)));
                }
            }
        }

        return keys;
    }

    private static List<string> ReadExclusions(SqliteConnection c, SqliteTransaction? tx, Guid sourceId)
    {
        var json = c.Scalar<string>(tx, "SELECT exclusions_json FROM Sources WHERE id = $id", ("$id", sourceId.ToDb()));
        return json is null ? [] : JsonSerializer.Deserialize<List<string>>(json) ?? [];
    }

    private static List<KnownLocation> ReadKnown(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var list = new List<KnownLocation>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            list.Add(new KnownLocation(
                r.GetString(0).ToGuid(), r.GetString(1).ToGuid(), r.GetString(2), r.GetInt64(3),
                r.GetNullableInt64(4)?.ToTime(), (AvailabilityStatus)r.GetInt32(5))
            {
                FileId = r.GetNullableString(6),
                VolumeSerial = r.GetNullableInt64(7),
            });
        }

        return list;
    }

    private static void RequireChanged(int changed, Guid sourceId)
    {
        if (changed == 0)
        {
            throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
        }
    }
}
