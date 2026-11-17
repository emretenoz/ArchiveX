using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Organization;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteCollectionService : ICollectionService
{
    private const string Columns = "c.id, c.parent_id, c.name, c.description, c.created_utc, c.modified_utc, c.is_smart";

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteCollectionService(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<LibraryCollection> CreateAsync(string name, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default)
    {
        var normalized = LibraryCollection.NormalizeName(name);
        return _db.WriteAsync(
            (c, tx) =>
            {
                if (parentId is { } p)
                {
                    RequireCollection(c, tx, p);
                }

                var id = Guid.CreateVersion7();
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    INSERT INTO Collections (id, parent_id, name, description, created_utc, modified_utc)
                    VALUES ($id, $parent, $name, $desc, $now, $now)
                    """,
                    ("$id", id.ToDb()), ("$parent", parentId?.ToDb()), ("$name", normalized),
                    ("$desc", string.IsNullOrWhiteSpace(description) ? null : description.Trim()), ("$now", now));
                return Get(c, tx, id)!;
            },
            cancellationToken);
    }

    public Task<LibraryCollection> CreateSmartAsync(string name, ItemQuery filter, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default)
    {
        var normalized = LibraryCollection.NormalizeName(name);
        ArgumentNullException.ThrowIfNull(filter);
        ItemQuerySql.Validate(filter);
        var json = SmartFilterJson.Serialize(filter);
        return _db.WriteAsync(
            (c, tx) =>
            {
                if (parentId is { } p)
                {
                    RequireCollection(c, tx, p);
                }

                RequireManualFilterTarget(c, tx, filter);
                var id = Guid.CreateVersion7();
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    INSERT INTO Collections (id, parent_id, name, description, is_smart, smart_query_json, created_utc, modified_utc)
                    VALUES ($id, $parent, $name, $desc, 1, $json, $now, $now)
                    """,
                    ("$id", id.ToDb()), ("$parent", parentId?.ToDb()), ("$name", normalized),
                    ("$desc", string.IsNullOrWhiteSpace(description) ? null : description.Trim()), ("$json", json), ("$now", now));
                return Get(c, tx, id)!;
            },
            cancellationToken);
    }

    public Task UpdateSmartFilterAsync(Guid collectionId, ItemQuery filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ItemQuerySql.Validate(filter);
        var json = SmartFilterJson.Serialize(filter);
        return _db.WriteAsync(
            (c, tx) =>
            {
                RequireCollection(c, tx, collectionId);
                if (!IsSmart(c, tx, collectionId))
                {
                    throw new CatalogConflictException("Only a smart collection has a filter.");
                }

                RequireManualFilterTarget(c, tx, filter, collectionId);
                c.Execute(tx, "UPDATE Collections SET smart_query_json = $json, modified_utc = $now WHERE id = $id",
                    ("$json", json), ("$now", _clock.UtcNow.ToDb()), ("$id", collectionId.ToDb()));
            },
            cancellationToken);
    }

    public Task<ItemQuery?> GetSmartFilterAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, "SELECT is_smart, smart_query_json FROM Collections WHERE id = $id", ("$id", collectionId.ToDb()));
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                {
                    throw new CatalogNotFoundException($"Collection {collectionId} does not exist.");
                }

                return reader.GetInt64(0) == 1 ? SmartFilterJson.Deserialize(reader.GetString(1)) : null;
            },
            cancellationToken);

    public Task<IReadOnlyList<LibraryCollection>> ListAllAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<LibraryCollection>>(
            c => Read(c, null, $"SELECT {Columns} FROM Collections c ORDER BY upper(c.name), c.id"),
            cancellationToken);

    /// <summary>
    /// Members per collection, trash excluded, empty collections omitted. Phase 8: counted from the primary key
    /// (collection_id, item_id) minus the members that are in the trash (see <see cref="SqliteTagService.CountSql"/>).
    /// </summary>
    internal const string CountSql = """
        SELECT a.collection_id, a.n - coalesce(t.n, 0)
        FROM (SELECT collection_id, count(*) AS n FROM CollectionItems GROUP BY collection_id) a
        LEFT JOIN (
            SELECT ci.collection_id AS collection_id, count(*) AS n
            FROM LibraryItems i CROSS JOIN CollectionItems ci ON ci.item_id = i.id
            WHERE i.trashed_utc IS NOT NULL
            GROUP BY ci.collection_id
        ) t ON t.collection_id = a.collection_id
        WHERE a.n - coalesce(t.n, 0) > 0
        """;

    public Task<IReadOnlyDictionary<Guid, long>> CountMembersAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyDictionary<Guid, long>>(
            c =>
            {
                var counts = new Dictionary<Guid, long>();
                using var command = c.Command(null, CountSql);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    counts[reader.GetString(0).ToGuid()] = reader.GetInt64(1);
                }

                return counts;
            },
            cancellationToken);

    public Task<LibraryCollection?> GetAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => Get(c, null, collectionId), cancellationToken);

    public Task<IReadOnlyList<LibraryCollection>> GetChildrenAsync(Guid? parentId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<LibraryCollection>>(
            c => Read(c, null,
                $"SELECT {Columns} FROM Collections c WHERE c.parent_id IS $p ORDER BY upper(c.name), c.id",
                ("$p", parentId?.ToDb())),
            cancellationToken);

    public Task RenameAsync(Guid collectionId, string name, CancellationToken cancellationToken = default)
    {
        var normalized = LibraryCollection.NormalizeName(name);
        return _db.WriteAsync(
            (c, tx) =>
            {
                RequireCollection(c, tx, collectionId);
                c.Execute(tx, "UPDATE Collections SET name = $n, modified_utc = $now WHERE id = $id",
                    ("$n", normalized), ("$now", _clock.UtcNow.ToDb()), ("$id", collectionId.ToDb()));
                SearchIndexWriter.ReindexMany(c, tx, MemberIds(c, tx, collectionId), _clock);
            },
            cancellationToken);
    }

    public Task MoveAsync(Guid collectionId, Guid? newParentId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                RequireCollection(c, tx, collectionId);
                if (newParentId is { } parent)
                {
                    RequireCollection(c, tx, parent);
                    var createsCycle = c.Scalar<long>(tx, """
                        WITH RECURSIVE ancestors(id) AS (
                            SELECT $parent
                            UNION
                            SELECT c.parent_id FROM Collections c JOIN ancestors a ON c.id = a.id WHERE c.parent_id IS NOT NULL
                        )
                        SELECT count(*) FROM ancestors WHERE id = $self
                        """,
                        ("$parent", parent.ToDb()), ("$self", collectionId.ToDb())) > 0;
                    if (createsCycle)
                    {
                        throw new CollectionCycleException("A collection cannot be moved into itself or one of its descendants.");
                    }
                }

                c.Execute(tx, "UPDATE Collections SET parent_id = $p, modified_utc = $now WHERE id = $id",
                    ("$p", newParentId?.ToDb()), ("$now", _clock.UtcNow.ToDb()), ("$id", collectionId.ToDb()));
            },
            cancellationToken);

    public Task DeleteAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                RequireCollection(c, tx, collectionId);
                if (c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE parent_id = $id", ("$id", collectionId.ToDb())) > 0)
                {
                    throw new CatalogConflictException("Move or delete the child collections first.");
                }

                var members = MemberIds(c, tx, collectionId);
                c.Execute(tx, "DELETE FROM Collections WHERE id = $id", ("$id", collectionId.ToDb()));
                SearchIndexWriter.ReindexMany(c, tx, members, _clock);
            },
            cancellationToken);

    public Task<int> AddItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return _db.WriteAsync(
            (c, tx) =>
            {
                RequireCollection(c, tx, collectionId);
                if (IsSmart(c, tx, collectionId))
                {
                    throw new CatalogConflictException("Items cannot be added to a smart collection; its contents come from its filter.");
                }

                ItemRows.RequireItems(c, tx, itemIds);
                var added = new List<Guid>();
                foreach (var id in itemIds.Distinct())
                {
                    if (c.Execute(tx, "INSERT OR IGNORE INTO CollectionItems (collection_id, item_id, added_utc) VALUES ($c, $i, $now)",
                        ("$c", collectionId.ToDb()), ("$i", id.ToDb()), ("$now", _clock.UtcNow.ToDb())) > 0)
                    {
                        added.Add(id);
                    }
                }

                SearchIndexWriter.ReindexMany(c, tx, added, _clock);
                return added.Count;
            },
            cancellationToken);
    }

    public Task<int> RemoveItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return _db.WriteAsync(
            (c, tx) =>
            {
                RequireCollection(c, tx, collectionId);
                var removed = new List<Guid>();
                foreach (var id in itemIds.Distinct())
                {
                    if (c.Execute(tx, "DELETE FROM CollectionItems WHERE collection_id = $c AND item_id = $i",
                        ("$c", collectionId.ToDb()), ("$i", id.ToDb())) > 0)
                    {
                        removed.Add(id);
                    }
                }

                SearchIndexWriter.ReindexMany(c, tx, removed, _clock);
                return removed.Count;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<LibraryCollection>> GetCollectionsForItemAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<LibraryCollection>>(
            c => Read(c, null,
                $"SELECT {Columns} FROM CollectionItems ci JOIN Collections c ON c.id = ci.collection_id WHERE ci.item_id = $i ORDER BY upper(c.name), c.id",
                ("$i", itemId.ToDb())),
            cancellationToken);

    private static List<Guid> MemberIds(SqliteConnection c, SqliteTransaction tx, Guid collectionId) =>
        SearchIndexWriter.ItemIds(c, tx, "SELECT item_id FROM CollectionItems WHERE collection_id = $c", ("$c", collectionId.ToDb()));

    private static void RequireCollection(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        if (c.Scalar<long>(tx, "SELECT count(*) FROM Collections WHERE id = $id", ("$id", id.ToDb())) == 0)
        {
            throw new CatalogNotFoundException($"Collection {id} does not exist.");
        }
    }

    private static bool IsSmart(SqliteConnection c, SqliteTransaction tx, Guid id) =>
        c.Scalar<long>(tx, "SELECT is_smart FROM Collections WHERE id = $id", ("$id", id.ToDb())) == 1;

    /// <summary>
    /// A filter may only narrow to a manual collection: smart collections have no stored members,
    /// and allowing them would let smart collections refer to each other in cycles.
    /// </summary>
    private static void RequireManualFilterTarget(SqliteConnection c, SqliteTransaction tx, ItemQuery filter, Guid? self = null)
    {
        if (filter.CollectionId is { } target)
        {
            RequireCollection(c, tx, target);
            if (IsSmart(c, tx, target))
            {
                throw new ArgumentException("A smart collection's filter cannot refer to another smart collection.", nameof(filter));
            }
        }

        // Phase 12 (ADR-086): compound conditions may refer to smart collections (their contents are evaluated in place), but
        // never in a cycle and at most SearchExpressionSql.MaxSmartDepth levels deep. Referenced collections must exist when saved.
        if (filter.Where is { } where)
        {
            foreach (var id in CollectionReferences(where))
            {
                RequireCollection(c, tx, id);
            }

            RequireNoCycle(c, tx, where, self, depth: 1, []);
        }
    }

    private static IEnumerable<Guid> CollectionReferences(Domain.Search.SearchExpression where) =>
        where.Terms().Where(t => t.Field == Domain.Search.SearchField.Collection && t.Id is not null).Select(t => t.Id!.Value).Distinct();

    private static void RequireNoCycle(SqliteConnection c, SqliteTransaction tx, Domain.Search.SearchExpression where, Guid? self, int depth, HashSet<Guid> visiting)
    {
        foreach (var id in CollectionReferences(where))
        {
            if (self == id || visiting.Contains(id))
            {
                throw new CollectionCycleException("A smart collection cannot include itself, directly or through other smart collections.");
            }

            using var command = c.Command(tx, "SELECT is_smart, smart_query_json FROM Collections WHERE id = $id", ("$id", id.ToDb()));
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.GetInt64(0) != 1 || reader.IsDBNull(1))
            {
                continue;
            }

            if (depth >= SearchExpressionSql.MaxSmartDepth)
            {
                throw new ArgumentException($"Smart collections can refer to each other at most {SearchExpressionSql.MaxSmartDepth} levels deep.", nameof(where));
            }

            ItemQuery inner;
            try
            {
                inner = SmartFilterJson.Deserialize(reader.GetString(1));
            }
            catch (FormatException)
            {
                continue; // an unreadable filter matches nothing; it cannot lead back here
            }

            if (inner.Where is { } next)
            {
                visiting.Add(id);
                RequireNoCycle(c, tx, next, self, depth + 1, visiting);
                visiting.Remove(id);
            }
        }
    }

    private static LibraryCollection? Get(SqliteConnection c, SqliteTransaction? tx, Guid id) =>
        Read(c, tx, $"SELECT {Columns} FROM Collections c WHERE c.id = $id", ("$id", id.ToDb())) is [var first, ..] ? first : null;

    private static List<LibraryCollection> Read(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var list = new List<LibraryCollection>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            list.Add(new LibraryCollection
            {
                Id = r.GetString(0).ToGuid(),
                ParentId = r.GetNullableString(1)?.ToGuid(),
                Name = r.GetString(2),
                Description = r.GetNullableString(3),
                CreatedUtc = r.GetInt64(4).ToTime(),
                ModifiedUtc = r.GetInt64(5).ToTime(),
                IsSmart = r.GetInt64(6) == 1,
            });
        }

        return list;
    }
}
