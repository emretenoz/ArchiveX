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
public sealed class SqliteSourceService : ISourceService, ISourceCatalog
{
    public const int MaxExclusions = 200;
    public const int MaxExclusionLength = 260;

    private const string SourceColumns = "s.id, s.root_path, s.display_name, s.is_enabled, s.availability, s.added_utc, s.last_scan_utc";
    private const string KnownColumns = "l.id, l.item_id, l.path, l.size_bytes, l.last_write_utc, l.availability";

    private readonly SqliteExecutor _db;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<SqliteSourceService> _logger;

    public SqliteSourceService(SqliteExecutor db, IAppPaths paths, IClock clock, ILogger<SqliteSourceService> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // ------------------------------------------------------------------ ISourceService

    public Task<Source> RegisterAsync(string rootPath, string? displayName = null, CancellationToken cancellationToken = default)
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
        if (!Directory.Exists(full))
        {
            throw new ArgumentException($"The folder '{full}' does not exist.", nameof(rootPath));
        }

        var key = PathKey.From(full);
        var name = string.IsNullOrWhiteSpace(displayName)
            ? (Path.GetFileName(full.TrimEnd('\\')) is { Length: > 0 } n ? n : full)
            : displayName.Trim();

        return _db.WriteAsync(
            (c, tx) =>
            {
                if (LibrarySettings.Overlaps(full, _paths.Root) || LibrarySettings.Overlaps(full, LibrarySettings.VaultRoot(c, tx, _paths)))
                {
                    throw new CatalogConflictException("The folder overlaps ArchiveX's own data or managed vault and cannot be indexed.");
                }

                using (var command = c.Command(tx, "SELECT root_path FROM Sources"))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var existing = reader.GetString(0);
                        if (LibrarySettings.Overlaps(full, existing))
                        {
                            throw new CatalogConflictException($"The folder overlaps the registered folder '{existing}'.");
                        }
                    }
                }

                var source = new Source
                {
                    Id = Guid.CreateVersion7(),
                    RootPath = full,
                    DisplayName = name,
                    Availability = AvailabilityStatus.Available,
                    AddedUtc = _clock.UtcNow,
                };
                c.Execute(tx, """
                    INSERT INTO Sources (id, root_path, root_key, display_name, is_enabled, availability, added_utc)
                    VALUES ($id, $root, $key, $name, 1, $a, $t)
                    """,
                    ("$id", source.Id.ToDb()), ("$root", full), ("$key", key), ("$name", name),
                    ("$a", (int)source.Availability), ("$t", source.AddedUtc.ToDb()));
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.registered",
                    "Folder registered for referenced indexing: " + full)
                {
                    Arguments = [full],
                });
                _logger.LogInformation("Source registered: {Root}", full);
                return source;
            },
            cancellationToken);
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
                    FROM Sources s ORDER BY upper(s.display_name), s.id
                    """);
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new SourceSummary(ReadSource(r), r.GetInt64(7), r.GetInt64(8)));
                }

                return list;
            },
            cancellationToken);

    public Task<IReadOnlyList<Source>> ListSourcesAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<Source>>(
            c =>
            {
                var list = new List<Source>();
                using var command = c.Command(null, $"SELECT {SourceColumns} FROM Sources s ORDER BY upper(s.display_name), s.id");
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
                        $"{locations} catalogued file(s) belong to this folder. Remove them from the library first; files on disk are never deleted.");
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

    public Task<ScanSession> BeginScanAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                RequireChanged(c.Execute(tx, "UPDATE Sources SET scan_number = scan_number + 1 WHERE id = $id", ("$id", sourceId.ToDb())), sourceId);
                var source = GetSource(c, tx, sourceId)!;
                var scanNumber = c.Scalar<long>(tx, "SELECT scan_number FROM Sources WHERE id = $id", ("$id", sourceId.ToDb()));
                var hadLocations = c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE source_id = $id", ("$id", sourceId.ToDb())) > 0;
                return new ScanSession(sourceId, source.RootPath, scanNumber, ReadExclusions(c, tx, sourceId), hadLocations);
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
                        new NewReferencedLocation(file.Path, file.SizeBytes) { SourceId = session.SourceId, LastWriteUtc = file.LastWriteUtc },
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
                        UPDATE FileLocations SET size_bytes = $size, last_write_utc = $lw, availability = 1, last_seen_utc = $now, seen_scan = $scan
                        WHERE id = $id
                        """,
                        ("$size", change.File.SizeBytes), ("$lw", change.File.LastWriteUtc.ToDb()), ("$now", now),
                        ("$scan", session.ScanNumber), ("$id", change.LocationId.ToDb()));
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
                                availability = 1, last_seen_utc = $now, seen_scan = $scan
                            WHERE id = $id
                            """,
                            ("$path", move.File.Path), ("$key", PathKey.From(move.File.Path)), ("$dir", CatalogWriter.DirectoryKey(move.File.Path)),
                            ("$size", move.File.SizeBytes), ("$lw", move.File.LastWriteUtc.ToDb()), ("$now", now),
                            ("$scan", session.ScanNumber), ("$id", move.LocationId.ToDb()));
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
                WHERE l.source_id = $s AND l.kind = 2 AND (l.seen_scan IS NULL OR l.seen_scan < $n) AND ($after IS NULL OR l.id > $after)
                ORDER BY l.id LIMIT $limit
                """,
                ("$s", session.SourceId.ToDb()), ("$n", session.ScanNumber), ("$after", afterLocationId?.ToDb()), ("$limit", limit)),
            cancellationToken);
    }

    public Task<int> MarkAllAsync(Guid sourceId, AvailabilityStatus status, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var items = SearchIndexWriter.ItemIds(c, tx,
                    "SELECT DISTINCT item_id FROM FileLocations WHERE source_id = $s AND kind = 2 AND availability NOT IN (5, $a)",
                    ("$s", sourceId.ToDb()), ("$a", (int)status));
                var changed = c.Execute(tx,
                    "UPDATE FileLocations SET availability = $a WHERE source_id = $s AND kind = 2 AND availability NOT IN (5, $a)",
                    ("$a", (int)status), ("$s", sourceId.ToDb()));
                foreach (var item in items)
                {
                    CatalogWriter.RefreshDerivedState(c, tx, item);
                }

                return changed;
            },
            cancellationToken);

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
    };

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
                r.GetNullableInt64(4)?.ToTime(), (AvailabilityStatus)r.GetInt32(5)));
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
