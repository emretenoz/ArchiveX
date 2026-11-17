using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteLibraryCatalog : ILibraryCatalog
{
    public const int MaxDisplayNameLength = CatalogWriter.MaxDisplayNameLength;
    public const int MaxDescriptionLength = CatalogWriter.MaxDescriptionLength;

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
        var name = CatalogWriter.NormalizeDisplayName(item.DisplayName);
        var description = CatalogWriter.NormalizeDescription(item.Description);
        ArgumentOutOfRangeException.ThrowIfNegative(item.SizeBytes);

        // Validated above so invalid input never opens a transaction.
        var normalized = item with { DisplayName = name, Description = description };
        return _db.WriteAsync(
            (c, tx) => ItemRows.GetItem(c, tx, CatalogWriter.AddItem(c, tx, _clock, normalized, location))!,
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

                var locationId = CatalogWriter.InsertLocation(c, tx, _clock, itemId, location);
                CatalogWriter.RefreshDerivedState(c, tx, itemId);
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

        var now = _clock.UtcNow;
        _ = BuildPageSql(query, now); // validates the query and the cursor before any database work

        return _db.ReadAsync(
            c =>
            {
                var (text, parameters, sort, withRank) = BuildPageSql(query, now, ItemQueryContext.Load(c));
                var items = new List<LibraryItem>(query.PageSize + 1);
                var ranks = new List<double>(withRank ? query.PageSize + 1 : 0);
                using (var command = c.Command(null, text, parameters))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        items.Add(ItemRows.ReadItem(reader));
                        if (withRank)
                        {
                            ranks.Add(reader.GetDouble(ItemRows.ColumnCount));
                        }
                    }
                }

                string? next = null;
                if (items.Count > query.PageSize)
                {
                    items.RemoveAt(items.Count - 1);
                    var last = items[^1];
                    var value = withRank
                        ? ranks[items.Count - 1].ToString("R", CultureInfo.InvariantCulture)
                        : SortValue(last, sort);
                    next = new ItemCursor(sort, query.Descending, value, last.Id).Encode();
                }

                return new Page<LibraryItem>(items, next);
            },
            cancellationToken);
    }

    public Task<long> CountItemsAsync(ItemQuery query, CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        _ = BuildCountSql(query, now); // validates the query before any database work
        return _db.ReadAsync(
            c =>
            {
                var (text, parameters) = BuildCountSql(query, now, ItemQueryContext.Load(c));
                return c.Scalar<long>(null, text, parameters);
            },
            cancellationToken);
    }

    /// <summary>The exact statement <see cref="QueryItemsAsync"/> runs (also used by query-plan tests).</summary>
    internal static (string Sql, (string, object?)[] Parameters, ItemSortField Sort, bool WithRank) BuildPageSql(ItemQuery query, DateTimeOffset now, ItemQueryContext? context = null)
    {
        var builder = ItemQuerySql.Create(query, now, context);
        var sort = builder.EffectiveSort;
        var cursor = query.Cursor is null ? null : ItemCursor.Decode(query.Cursor, query, sort);

        // Relevance is always best match first (lowest bm25); Descending applies to the other fields only.
        var descending = sort != ItemSortField.Relevance && query.Descending;
        var column = builder.SortExpression;
        var direction = descending ? "DESC" : "ASC";
        var comparison = descending ? "<" : ">";
        var withRank = sort == ItemSortField.Relevance;

        var sql = builder.Build(withRank ? ItemRows.Columns + ", " + column : ItemRows.Columns);
        if (cursor is not null)
        {
            sql.Append(CultureInfo.InvariantCulture, $" AND ({column} {comparison} $cv OR ({column} = $cv AND i.id {comparison} $cid))");
            builder.AddParameter("$cv", cursor.SqlValue);
            builder.AddParameter("$cid", cursor.Id.ToDb());
        }

        sql.Append(CultureInfo.InvariantCulture, $" ORDER BY {column} {direction}, i.id {direction} LIMIT $limit");
        builder.AddParameter("$limit", query.PageSize + 1);
        return (sql.ToString(), builder.Parameters.ToArray(), sort, withRank);
    }

    /// <summary>The exact statement <see cref="CountItemsAsync"/> runs.</summary>
    internal static (string Sql, (string, object?)[] Parameters) BuildCountSql(ItemQuery query, DateTimeOffset now, ItemQueryContext? context = null)
    {
        var builder = ItemQuerySql.Create(query, now, context);
        if (builder.IsFolderOnlyCount)
        {
            return (builder.FolderCountSql(), builder.Parameters.ToArray());
        }

        return (builder.Build("count(*)", forCount: true).ToString(), builder.Parameters.ToArray());
    }

    public Task RenameAsync(Guid itemId, string displayName, CancellationToken cancellationToken = default)
    {
        var name = CatalogWriter.NormalizeDisplayName(displayName);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var changed = c.Execute(tx,
                    "UPDATE LibraryItems SET display_name = $name, sort_name = $sort, modified_utc = $now WHERE id = $id",
                    ("$name", name), ("$sort", CatalogWriter.SortKey(name)), ("$now", _clock.UtcNow.ToDb()), ("$id", itemId.ToDb()));
                RequireChanged(changed, itemId);
                SearchIndexWriter.Reindex(c, tx, itemId, _clock);
            },
            cancellationToken);
    }

    public Task SetDescriptionAsync(Guid itemId, string? description, CancellationToken cancellationToken = default)
    {
        var normalized = CatalogWriter.NormalizeDescription(description);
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
                CatalogWriter.RefreshDerivedState(c, tx, itemId.ToGuid());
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
                CatalogWriter.RegisterBlob(c, tx, blob);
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
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Metadata, ActivityResult.Succeeded,
                        trashed ? "item.trashed" : "item.restored",
                        trashed ? "Item moved to ArchiveX trash (files untouched)" : "Item restored from ArchiveX trash")
                    {
                        ItemId = id,
                    });
                }

                _logger.LogInformation("{Count} item(s) {Action}", itemIds.Count, trashed ? "moved to trash" : "restored");
            },
            cancellationToken);
    }

    private static string SortValue(LibraryItem item, ItemSortField sort) => sort switch
    {
        ItemSortField.Name => CatalogWriter.SortKey(item.DisplayName),
        ItemSortField.Added => item.AddedUtc.ToDb().ToString(CultureInfo.InvariantCulture),
        ItemSortField.Size => item.SizeBytes.ToString(CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(sort)),
    };

    private static void RequireChanged(int changed, Guid itemId)
    {
        if (changed == 0)
        {
            throw new CatalogNotFoundException($"Item {itemId} does not exist.");
        }
    }
}
