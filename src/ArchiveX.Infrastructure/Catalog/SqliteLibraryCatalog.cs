using System.Globalization;
using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteLibraryCatalog : ILibraryCatalog
{
    public const int MaxDisplayNameLength = 1024;
    public const int MaxDescriptionLength = 10_000;

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;
    private readonly ILogger<SqliteLibraryCatalog> _logger;

    public SqliteLibraryCatalog(SqliteExecutor db, IClock clock, ILogger<SqliteLibraryCatalog> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<LibraryItem> AddItemAsync(NewLibraryItem item, NewLocation location, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(location);
        var name = NormalizeDisplayName(item.DisplayName);
        var description = NormalizeDescription(item.Description);
        ArgumentOutOfRangeException.ThrowIfNegative(item.SizeBytes);

        return _db.WriteAsync(
            (c, tx) =>
            {
                var id = Guid.CreateVersion7();
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    INSERT INTO LibraryItems (id, display_name, sort_name, extension, description, size_bytes, content_hash, added_utc, modified_utc)
                    VALUES ($id, $name, $sort, $ext, $desc, $size, $hash, $now, $now)
                    """,
                    ("$id", id.ToDb()), ("$name", name), ("$sort", SortKey(name)), ("$ext", LibraryItem.ExtensionOf(name)),
                    ("$desc", description), ("$size", item.SizeBytes),
                    ("$hash", item.ContentHash.IsEmpty ? null : item.ContentHash.Value), ("$now", now));

                InsertLocation(c, tx, id, location);
                RefreshDerivedState(c, tx, id);
                SearchIndexWriter.Reindex(c, tx, id, _clock);
                return ItemRows.GetItem(c, tx, id)!;
            },
            cancellationToken);
    }

    public Task<FileLocation> AddLocationAsync(Guid itemId, NewLocation location, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        return _db.WriteAsync(
            (c, tx) =>
            {
                if (!ItemRows.ItemExists(c, tx, itemId))
                {
                    throw new CatalogNotFoundException($"Item {itemId} does not exist.");
                }

                var locationId = InsertLocation(c, tx, itemId, location);
                RefreshDerivedState(c, tx, itemId);
                SearchIndexWriter.Reindex(c, tx, itemId, _clock);
                using var command = c.Command(tx, $"SELECT {ItemRows.LocationColumns} FROM FileLocations l WHERE l.id = $id", ("$id", locationId.ToDb()));
                using var reader = command.ExecuteReader();
                reader.Read();
                return ItemRows.ReadLocation(reader);
            },
            cancellationToken);
    }

    public Task<LibraryItem?> GetItemAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => ItemRows.GetItem(c, null, itemId), cancellationToken);

    public Task<IReadOnlyList<FileLocation>> GetLocationsAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<FileLocation>>(
            c =>
            {
                var list = new List<FileLocation>();
                using var command = c.Command(null,
                    $"SELECT {ItemRows.LocationColumns} FROM FileLocations l WHERE l.item_id = $id ORDER BY l.kind, l.added_utc",
                    ("$id", itemId.ToDb()));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(ItemRows.ReadLocation(reader));
                }

                return list;
            },
            cancellationToken);

    public Task<LibraryItem?> FindByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        var key = PathKey.From(path);
        return _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null,
                    $"SELECT {ItemRows.Columns} FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id WHERE l.kind = 2 AND l.path_key = $key",
                    ("$key", key));
                using var reader = command.ExecuteReader();
                return reader.Read() ? ItemRows.ReadItem(reader) : null;
            },
            cancellationToken);
    }

    public Task<Page<LibraryItem>> QueryItemsAsync(ItemQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.PageSize is < 1 or > ItemQuery.MaxPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(query), $"Page size must be 1-{ItemQuery.MaxPageSize}.");
        }

        var cursor = query.Cursor is null ? null : ItemCursor.Decode(query.Cursor, query);
        var column = SortColumn(query.Sort);
        var direction = query.Descending ? "DESC" : "ASC";
        var comparison = query.Descending ? "<" : ">";

        var parameters = new List<(string, object?)>();
        var sql = new StringBuilder("SELECT ").Append(ItemRows.Columns).Append(" FROM LibraryItems i WHERE ");
        AppendFilters(sql, parameters, query);
        if (cursor is not null)
        {
            sql.Append(CultureInfo.InvariantCulture, $" AND ({column} {comparison} $cv OR ({column} = $cv AND i.id {comparison} $cid))");
            parameters.Add(("$cv", query.Sort == ItemSortField.Name ? cursor.Value : long.Parse(cursor.Value, CultureInfo.InvariantCulture)));
            parameters.Add(("$cid", cursor.Id.ToDb()));
        }

        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {column} {direction}, i.id {direction} LIMIT $limit");
        parameters.Add(("$limit", query.PageSize + 1));
        var text = sql.ToString();

        return _db.ReadAsync(
            c =>
            {
                var items = new List<LibraryItem>(query.PageSize + 1);
                using (var command = c.Command(null, text, [.. parameters]))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        items.Add(ItemRows.ReadItem(reader));
                    }
                }

                string? next = null;
                if (items.Count > query.PageSize)
                {
                    items.RemoveAt(items.Count - 1);
                    var last = items[^1];
                    next = new ItemCursor(query.Sort, query.Descending, SortValue(last, query.Sort), last.Id).Encode();
                }

                return new Page<LibraryItem>(items, next);
            },
            cancellationToken);
    }

    public Task<long> CountItemsAsync(ItemQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<(string, object?)>();
        var sql = new StringBuilder("SELECT count(*) FROM LibraryItems i WHERE ");
        AppendFilters(sql, parameters, query);
        var text = sql.ToString();
        return _db.ReadAsync(c => c.Scalar<long>(null, text, [.. parameters]), cancellationToken);
    }

    public Task RenameAsync(Guid itemId, string displayName, CancellationToken cancellationToken = default)
    {
        var name = NormalizeDisplayName(displayName);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var changed = c.Execute(tx,
                    "UPDATE LibraryItems SET display_name = $name, sort_name = $sort, modified_utc = $now WHERE id = $id",
                    ("$name", name), ("$sort", SortKey(name)), ("$now", _clock.UtcNow.ToDb()), ("$id", itemId.ToDb()));
                RequireChanged(changed, itemId);
                SearchIndexWriter.Reindex(c, tx, itemId, _clock);
            },
            cancellationToken);
    }

    public Task SetDescriptionAsync(Guid itemId, string? description, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeDescription(description);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var changed = c.Execute(tx,
                    "UPDATE LibraryItems SET description = $d, modified_utc = $now WHERE id = $id",
                    ("$d", normalized), ("$now", _clock.UtcNow.ToDb()), ("$id", itemId.ToDb()));
                RequireChanged(changed, itemId);
                SearchIndexWriter.Reindex(c, tx, itemId, _clock);
            },
            cancellationToken);
    }

    public Task SetFavoriteAsync(IReadOnlyCollection<Guid> itemIds, bool isFavorite, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return _db.WriteAsync(
            (c, tx) =>
            {
                ItemRows.RequireItems(c, tx, itemIds);
                foreach (var id in itemIds)
                {
                    c.Execute(tx, "UPDATE LibraryItems SET is_favorite = $f, modified_utc = $now WHERE id = $id",
                        ("$f", isFavorite ? 1 : 0), ("$now", _clock.UtcNow.ToDb()), ("$id", id.ToDb()));
                }
            },
            cancellationToken);
    }

    public Task MoveToTrashAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default) =>
        SetTrashed(itemIds, trashed: true, cancellationToken);

    public Task RestoreFromTrashAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default) =>
        SetTrashed(itemIds, trashed: false, cancellationToken);

    public Task SetLocationAvailabilityAsync(Guid locationId, AvailabilityStatus availability, DateTimeOffset? seenUtc, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(availability))
        {
            throw new ArgumentOutOfRangeException(nameof(availability));
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                var itemId = c.Scalar<string>(tx, "SELECT item_id FROM FileLocations WHERE id = $id", ("$id", locationId.ToDb()))
                    ?? throw new CatalogNotFoundException($"Location {locationId} does not exist.");
                c.Execute(tx,
                    "UPDATE FileLocations SET availability = $a, last_seen_utc = coalesce($seen, last_seen_utc) WHERE id = $id",
                    ("$a", (int)availability), ("$seen", seenUtc?.ToDb()), ("$id", locationId.ToDb()));
                RefreshDerivedState(c, tx, itemId.ToGuid());
            },
            cancellationToken);
    }

    public Task RegisterBlobAsync(ManagedBlob blob, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.Hash.IsEmpty)
        {
            throw new ArgumentException("Blob hash is required.", nameof(blob));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(blob.SizeBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(blob.RelativePath);

        return _db.WriteAsync(
            (c, tx) =>
            {
                using (var command = c.Command(tx, "SELECT size_bytes, relative_path FROM ManagedBlobs WHERE hash = $h", ("$h", blob.Hash.Value)))
                using (var reader = command.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        if (reader.GetInt64(0) != blob.SizeBytes || !string.Equals(reader.GetString(1), blob.RelativePath, StringComparison.Ordinal))
                        {
                            throw new CatalogConflictException($"Blob {blob.Hash} is already registered with different size or path.");
                        }

                        return;
                    }
                }

                c.Execute(tx, """
                    INSERT INTO ManagedBlobs (hash, size_bytes, relative_path, stored_utc, last_verified_utc)
                    VALUES ($h, $s, $p, $t, $v)
                    """,
                    ("$h", blob.Hash.Value), ("$s", blob.SizeBytes), ("$p", blob.RelativePath),
                    ("$t", blob.StoredUtc.ToDb()), ("$v", blob.LastVerifiedUtc?.ToDb()));
            },
            cancellationToken);
    }

    public Task<ManagedBlob?> GetBlobAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null,
                    "SELECT hash, size_bytes, relative_path, stored_utc, last_verified_utc FROM ManagedBlobs WHERE hash = $h",
                    ("$h", hash.Value));
                using var reader = command.ExecuteReader();
                return reader.Read()
                    ? new ManagedBlob
                    {
                        Hash = ContentHash.Parse(reader.GetString(0)),
                        SizeBytes = reader.GetInt64(1),
                        RelativePath = reader.GetString(2),
                        StoredUtc = reader.GetInt64(3).ToTime(),
                        LastVerifiedUtc = reader.GetNullableInt64(4)?.ToTime(),
                    }
                    : null;
            },
            cancellationToken);

    public Task<int> GetBlobReferenceCountAsync(ContentHash hash, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c => (int)c.Scalar<long>(null,
                "SELECT (SELECT count(*) FROM FileLocations WHERE kind = 1 AND blob_hash = $h) + (SELECT count(*) FROM FileVersions WHERE blob_hash = $h)",
                ("$h", hash.Value)),
            cancellationToken);

    private Task SetTrashed(IReadOnlyCollection<Guid> itemIds, bool trashed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return _db.WriteAsync(
            (c, tx) =>
            {
                ItemRows.RequireItems(c, tx, itemIds);
                var now = _clock.UtcNow.ToDb();
                foreach (var id in itemIds)
                {
                    c.Execute(tx,
                        trashed
                            ? "UPDATE LibraryItems SET trashed_utc = $now, modified_utc = $now WHERE id = $id AND trashed_utc IS NULL"
                            : "UPDATE LibraryItems SET trashed_utc = NULL, modified_utc = $now WHERE id = $id AND trashed_utc IS NOT NULL",
                        ("$now", now), ("$id", id.ToDb()));
                    c.Execute(tx,
                        "INSERT INTO ActivityLog (occurred_utc, kind, item_id, message) VALUES ($now, $kind, $id, $msg)",
                        ("$now", now), ("$kind", trashed ? "item.trashed" : "item.restored"), ("$id", id.ToDb()),
                        ("$msg", trashed ? "Item moved to ArchiveX trash (files untouched)" : "Item restored from ArchiveX trash"));
                }

                _logger.LogInformation("{Count} item(s) {Action}", itemIds.Count, trashed ? "moved to trash" : "restored");
            },
            cancellationToken);
    }

    private Guid InsertLocation(SqliteConnection c, SqliteTransaction tx, Guid itemId, NewLocation location)
    {
        var id = Guid.CreateVersion7();
        var now = _clock.UtcNow.ToDb();
        switch (location)
        {
            case NewReferencedLocation r:
            {
                ArgumentOutOfRangeException.ThrowIfNegative(r.SizeBytes);
                var key = PathKey.From(r.Path);
                if (r.SourceId is { } sourceId &&
                    c.Scalar<long>(tx, "SELECT count(*) FROM Sources WHERE id = $s", ("$s", sourceId.ToDb())) == 0)
                {
                    throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
                }

                try
                {
                    c.Execute(tx, """
                        INSERT INTO FileLocations (id, item_id, kind, source_id, path, path_key, availability, size_bytes, last_write_utc, last_seen_utc, added_utc)
                        VALUES ($id, $item, 2, $src, $path, $key, $a, $size, $lw, $now, $now)
                        """,
                        ("$id", id.ToDb()), ("$item", itemId.ToDb()), ("$src", r.SourceId?.ToDb()), ("$path", r.Path.Trim()),
                        ("$key", key), ("$a", (int)r.Availability), ("$size", r.SizeBytes), ("$lw", r.LastWriteUtc?.ToDb()), ("$now", now));
                }
                catch (SqliteException ex) when (ex.IsUniqueViolation())
                {
                    throw new CatalogConflictException($"The file '{r.Path}' is already in the library.", ex);
                }

                break;
            }

            case NewManagedLocation m:
            {
                if (m.BlobHash.IsEmpty)
                {
                    throw new ArgumentException("Managed location needs a blob hash.", nameof(location));
                }

                var size = c.Scalar<long?>(tx, "SELECT size_bytes FROM ManagedBlobs WHERE hash = $h", ("$h", m.BlobHash.Value))
                    ?? throw new CatalogNotFoundException($"Blob {m.BlobHash} is not registered in the managed store.");
                c.Execute(tx, """
                    INSERT INTO FileLocations (id, item_id, kind, blob_hash, availability, size_bytes, last_seen_utc, added_utc)
                    VALUES ($id, $item, 1, $h, $a, $size, $now, $now)
                    """,
                    ("$id", id.ToDb()), ("$item", itemId.ToDb()), ("$h", m.BlobHash.Value),
                    ("$a", (int)AvailabilityStatus.Available), ("$size", size), ("$now", now));
                break;
            }

            default:
                throw new ArgumentException($"Unsupported location type {location.GetType().Name}.", nameof(location));
        }

        return id;
    }

    /// <summary>Recomputes the denormalized storage presence and availability of an item from its locations.</summary>
    internal static void RefreshDerivedState(SqliteConnection c, SqliteTransaction tx, Guid itemId)
    {
        var presence = StoragePresence.None;
        var statuses = new List<AvailabilityStatus>();
        using (var command = c.Command(tx, "SELECT kind, availability FROM FileLocations WHERE item_id = $id", ("$id", itemId.ToDb())))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                presence |= (StorageKind)reader.GetInt32(0) == StorageKind.Managed ? StoragePresence.Managed : StoragePresence.Referenced;
                statuses.Add((AvailabilityStatus)reader.GetInt32(1));
            }
        }

        c.Execute(tx, "UPDATE LibraryItems SET storage_presence = $p, availability = $a WHERE id = $id",
            ("$p", (int)presence), ("$a", (int)Availability.Combine(statuses)), ("$id", itemId.ToDb()));
    }

    private static void AppendFilters(StringBuilder sql, List<(string, object?)> parameters, ItemQuery query)
    {
        sql.Append(query.Trashed ? "i.trashed_utc IS NOT NULL" : "i.trashed_utc IS NULL");
        if (query.Storage != StoragePresence.None)
        {
            sql.Append(" AND (i.storage_presence & $sp) = $sp");
            parameters.Add(("$sp", (int)query.Storage));
        }

        if (query.FavoritesOnly)
        {
            sql.Append(" AND i.is_favorite = 1");
        }

        if (query.CollectionId is { } collectionId)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id = $col)");
            parameters.Add(("$col", collectionId.ToDb()));
        }

        if (query.TagId is { } tagId)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM ItemTags it WHERE it.item_id = i.id AND it.tag_id = $tag)");
            parameters.Add(("$tag", tagId.ToDb()));
        }
    }

    private static string SortColumn(ItemSortField sort) => sort switch
    {
        ItemSortField.Name => "i.sort_name",
        ItemSortField.Added => "i.added_utc",
        ItemSortField.Size => "i.size_bytes",
        _ => throw new ArgumentOutOfRangeException(nameof(sort)),
    };

    private static string SortValue(LibraryItem item, ItemSortField sort) => sort switch
    {
        ItemSortField.Name => SortKey(item.DisplayName),
        ItemSortField.Added => item.AddedUtc.ToDb().ToString(CultureInfo.InvariantCulture),
        ItemSortField.Size => item.SizeBytes.ToString(CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(sort)),
    };

    /// <summary>Case-insensitive sort key (ordinal comparison of invariant upper case).</summary>
    internal static string SortKey(string displayName) => displayName.ToUpperInvariant();

    private static string NormalizeDisplayName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxDisplayNameLength)
        {
            throw new ArgumentException($"Display name must be 1-{MaxDisplayNameLength} characters.", nameof(name));
        }

        return trimmed;
    }

    private static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var trimmed = description.Trim();
        return trimmed.Length > MaxDescriptionLength
            ? throw new ArgumentException($"Description must be at most {MaxDescriptionLength} characters.", nameof(description))
            : trimmed;
    }

    private static void RequireChanged(int changed, Guid itemId)
    {
        if (changed == 0)
        {
            throw new CatalogNotFoundException($"Item {itemId} does not exist.");
        }
    }
}
