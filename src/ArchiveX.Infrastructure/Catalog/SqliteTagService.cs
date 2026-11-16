using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Organization;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteTagService : ITagService
{
    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteTagService(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<Tag> CreateAsync(string name, string? color = null, CancellationToken cancellationToken = default)
    {
        var normalized = Tag.NormalizeName(name);
        var normalizedColor = Tag.NormalizeColor(color);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var id = Guid.CreateVersion7();
                try
                {
                    c.Execute(tx, "INSERT INTO Tags (id, name, name_key, color) VALUES ($id, $n, $k, $c)",
                        ("$id", id.ToDb()), ("$n", normalized), ("$k", NameKey(normalized)), ("$c", normalizedColor));
                }
                catch (SqliteException ex) when (ex.IsUniqueViolation())
                {
                    throw new CatalogConflictException($"A tag named '{normalized}' already exists.", ex);
                }

                return new Tag { Id = id, Name = normalized, Color = normalizedColor };
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<Tag>> ListAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<Tag>>(c => Read(c, null, "SELECT id, name, color FROM Tags ORDER BY name_key"), cancellationToken);

    public Task<IReadOnlyDictionary<Guid, long>> CountItemsAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyDictionary<Guid, long>>(
            c =>
            {
                var counts = new Dictionary<Guid, long>();
                using var command = c.Command(null, """
                    SELECT it.tag_id, count(*)
                    FROM ItemTags it JOIN LibraryItems i ON i.id = it.item_id
                    WHERE i.trashed_utc IS NULL
                    GROUP BY it.tag_id
                    """);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    counts[reader.GetString(0).ToGuid()] = reader.GetInt64(1);
                }

                return counts;
            },
            cancellationToken);

    public Task RenameAsync(Guid tagId, string name, CancellationToken cancellationToken = default)
    {
        var normalized = Tag.NormalizeName(name);
        return _db.WriteAsync(
            (c, tx) =>
            {
                try
                {
                    Require(c.Execute(tx, "UPDATE Tags SET name = $n, name_key = $k WHERE id = $id",
                        ("$n", normalized), ("$k", NameKey(normalized)), ("$id", tagId.ToDb())), tagId);
                }
                catch (SqliteException ex) when (ex.IsUniqueViolation())
                {
                    throw new CatalogConflictException($"A tag named '{normalized}' already exists.", ex);
                }

                SearchIndexWriter.ReindexMany(c, tx, TaggedItems(c, tx, tagId), _clock);
            },
            cancellationToken);
    }

    public Task SetColorAsync(Guid tagId, string? color, CancellationToken cancellationToken = default)
    {
        var normalizedColor = Tag.NormalizeColor(color);
        return _db.WriteAsync(
            (c, tx) => Require(c.Execute(tx, "UPDATE Tags SET color = $c WHERE id = $id",
                ("$c", normalizedColor), ("$id", tagId.ToDb())), tagId),
            cancellationToken);
    }

    public Task DeleteAsync(Guid tagId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var items = TaggedItems(c, tx, tagId);
                Require(c.Execute(tx, "DELETE FROM Tags WHERE id = $id", ("$id", tagId.ToDb())), tagId);
                SearchIndexWriter.ReindexMany(c, tx, items, _clock);
            },
            cancellationToken);

    public Task<int> AssignAsync(Guid tagId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default) =>
        Change(tagId, itemIds, "INSERT OR IGNORE INTO ItemTags (item_id, tag_id) VALUES ($i, $t)", requireItems: true, cancellationToken);

    public Task<int> UnassignAsync(Guid tagId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default) =>
        Change(tagId, itemIds, "DELETE FROM ItemTags WHERE item_id = $i AND tag_id = $t", requireItems: false, cancellationToken);

    public Task<IReadOnlyList<Tag>> GetTagsForItemAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<Tag>>(
            c => Read(c, null,
                "SELECT t.id, t.name, t.color FROM ItemTags it JOIN Tags t ON t.id = it.tag_id WHERE it.item_id = $i ORDER BY t.name_key",
                ("$i", itemId.ToDb())),
            cancellationToken);

    private Task<int> Change(Guid tagId, IReadOnlyCollection<Guid> itemIds, string sql, bool requireItems, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        return _db.WriteAsync(
            (c, tx) =>
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM Tags WHERE id = $id", ("$id", tagId.ToDb())) == 0)
                {
                    throw new CatalogNotFoundException($"Tag {tagId} does not exist.");
                }

                if (requireItems)
                {
                    ItemRows.RequireItems(c, tx, itemIds);
                }

                var changed = new List<Guid>();
                foreach (var id in itemIds.Distinct())
                {
                    if (c.Execute(tx, sql, ("$i", id.ToDb()), ("$t", tagId.ToDb())) > 0)
                    {
                        changed.Add(id);
                    }
                }

                SearchIndexWriter.ReindexMany(c, tx, changed, _clock);
                return changed.Count;
            },
            cancellationToken);
    }

    /// <summary>Case-insensitive uniqueness key, culture-invariant.</summary>
    internal static string NameKey(string name) => name.ToUpperInvariant();

    private static List<Guid> TaggedItems(SqliteConnection c, SqliteTransaction tx, Guid tagId) =>
        SearchIndexWriter.ItemIds(c, tx, "SELECT item_id FROM ItemTags WHERE tag_id = $t", ("$t", tagId.ToDb()));

    private static void Require(int changed, Guid tagId)
    {
        if (changed == 0)
        {
            throw new CatalogNotFoundException($"Tag {tagId} does not exist.");
        }
    }

    private static List<Tag> Read(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var list = new List<Tag>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            list.Add(new Tag { Id = r.GetString(0).ToGuid(), Name = r.GetString(1), Color = r.GetNullableString(2) });
        }

        return list;
    }
}
