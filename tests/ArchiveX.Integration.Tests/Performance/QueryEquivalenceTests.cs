using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 8 rewrote several catalog statements for speed (search driven from matches, membership counts driven from
/// membership rows, value-list storage filter, dashboard and tag/collection counts by subtraction). These tests run on
/// every CI build and compare the new statements with the Phase 7 formulations (kept here verbatim as references) on a
/// synthetic catalog of 3,000 records with trashed items, tags, nested collections, managed and referenced copies.
/// Any difference in returned rows, order or counts fails.
/// </summary>
public class QueryEquivalenceTests : IAsyncLifetime
{
    private const int Items = 3000;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestDirectory _dir = new();
    private TestLibrary _lib = null!;

    public async ValueTask InitializeAsync()
    {
        _lib = await TestLibrary.CreateAsync(_dir);
        SyntheticCatalog.Seed(_lib.Connections, Items);
        // Items with both kinds of copy and an item whose tags/collection membership is in the trash.
        using var c = _lib.Connections.Open();
        Exec(c, "UPDATE LibraryItems SET storage_presence = 3 WHERE rowid % 97 = 0");
        Exec(c, "UPDATE LibraryItems SET trashed_utc = 1 WHERE rowid % 53 = 0");
    }

    public ValueTask DisposeAsync()
    {
        _lib.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    public static TheoryData<string> Texts() => ["tatil", "rapor fatura", "ra", "0001234", "tag07", "collection12", "jpg", "zzzqqq", "-_-", "İSTANBUL ılık", "RAPOR-FATURA"];

    private static IEnumerable<ItemQuery> Filters()
    {
        var all = new ItemQuery { PageSize = 250 };
        yield return all;
        yield return all with { Trashed = true };
        yield return all with { Kind = FileKind.Image };
        yield return all with { Kind = FileKind.Other };
        yield return all with { FavoritesOnly = true };
        yield return all with { Storage = StoragePresence.Managed };
        yield return all with { Storage = StoragePresence.Referenced };
        yield return all with { Storage = StoragePresence.Both };
        yield return all with { TagId = SyntheticCatalog.TagId(0) };
        yield return all with { TagId = SyntheticCatalog.TagId(30) };
        yield return all with { CollectionId = SyntheticCatalog.CollectionId(12) };
        yield return all with { CollectionId = SyntheticCatalog.CollectionId(1), IncludeSubcollections = true };
        yield return all with { SourceId = SyntheticCatalog.SourceId };
        yield return all with { MinSizeBytes = 1 << 20, MaxSizeBytes = 100 << 20, AddedWithinDays = 400 };
        yield return all with { TagId = SyntheticCatalog.TagId(0), CollectionId = SyntheticCatalog.CollectionId(3), Storage = StoragePresence.Referenced };
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task Search_returns_the_same_rows_and_order_as_the_phase7_statement(string text)
    {
        foreach (var filter in Filters())
        {
            foreach (var sort in new[] { ItemSortField.Relevance, ItemSortField.Name, ItemSortField.Added, ItemSortField.Size })
            {
                foreach (var descending in new[] { false, true })
                {
                    var query = filter with { Text = text, Sort = sort, Descending = descending };
                    var actual = await AllPagesAsync(query);
                    var expected = Reference(query);
                    Assert.Equal(expected, actual);
                    Assert.Equal(expected.Count, await _lib.Catalog.CountItemsAsync(query, Ct));
                }
            }
        }
    }

    [Fact]
    public async Task Filters_without_text_return_the_same_rows_and_counts()
    {
        foreach (var filter in Filters())
        {
            foreach (var sort in new[] { ItemSortField.Name, ItemSortField.Added, ItemSortField.Size })
            {
                var query = filter with { Sort = sort, Descending = sort == ItemSortField.Added };
                var expected = Reference(query);
                Assert.Equal(expected, await AllPagesAsync(query));
                Assert.Equal(expected.Count, await _lib.Catalog.CountItemsAsync(query, Ct));
            }
        }
    }

    [Fact]
    public async Task Tag_collection_and_dashboard_counts_match_the_phase7_statements()
    {
        using var c = _lib.Connections.Open();
        var tags = await _lib.Tags.CountItemsAsync(Ct);
        Assert.Equal(GroupCounts(c, "SELECT it.tag_id, count(*) FROM ItemTags it JOIN LibraryItems i ON i.id = it.item_id WHERE i.trashed_utc IS NULL GROUP BY it.tag_id"), tags);

        var collections = await _lib.Collections.CountMembersAsync(Ct);
        Assert.Equal(GroupCounts(c, "SELECT ci.collection_id, count(*) FROM CollectionItems ci JOIN LibraryItems i ON i.id = ci.item_id WHERE i.trashed_utc IS NULL GROUP BY ci.collection_id"), collections);

        // A tag whose only item is in the trash is omitted, as before.
        var lonely = await _lib.Tags.CreateAsync("lonely", null, Ct);
        var trashed = Scalar<string>(c, "SELECT id FROM LibraryItems WHERE trashed_utc IS NOT NULL LIMIT 1");
        await _lib.Tags.AssignAsync(lonely.Id, [Guid.Parse(trashed)], Ct);
        Assert.False((await _lib.Tags.CountItemsAsync(Ct)).ContainsKey(lonely.Id));

        var stats = await _lib.Statistics.GetAsync(Ct);
        using var command = c.CreateCommand();
        command.CommandText = """
            SELECT
                (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL),
                (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND (storage_presence & 1) = 1),
                (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND (storage_presence & 2) = 2),
                (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NOT NULL),
                (SELECT coalesce(sum(size_bytes), 0) FROM ManagedBlobs),
                (SELECT coalesce(sum(l.size_bytes), 0) FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                    WHERE l.kind = 2 AND i.trashed_utc IS NULL)
            """;
        using var r = command.ExecuteReader();
        r.Read();
        Assert.Equal(r.GetInt64(0), stats.ItemCount);
        Assert.Equal(r.GetInt64(1), stats.ManagedItemCount);
        Assert.Equal(r.GetInt64(2), stats.ReferencedItemCount);
        Assert.Equal(r.GetInt64(3), stats.TrashedItemCount);
        Assert.Equal(r.GetInt64(4), stats.ManagedStoredBytes);
        Assert.Equal(r.GetInt64(5), stats.ReferencedBytes);
    }

    private async Task<List<string>> AllPagesAsync(ItemQuery query)
    {
        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = await _lib.Catalog.QueryItemsAsync(query with { Cursor = cursor }, Ct);
            ids.AddRange(page.Items.Select(i => i.Id.ToString("D")));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return ids;
    }

    /// <summary>The Phase 7 statement shape, rebuilt here as an independent reference (full list, no paging).</summary>
    private List<string> Reference(ItemQuery q)
    {
        var match = SqliteCatalogSearch.BuildMatchExpression(q.Text);
        var needle = ItemQuerySql.NameNeedle(q.Text);
        var hasText = match is not null || needle is not null;
        var sort = q.Sort == ItemSortField.Relevance && !hasText ? ItemSortField.Name : q.Sort;
        var p = new List<(string, object?)>();
        var sql = new System.Text.StringBuilder();
        if (q.CollectionId is not null && q.IncludeSubcollections)
        {
            sql.Append("WITH RECURSIVE scope(id) AS (SELECT $col UNION SELECT c.id FROM Collections c JOIN scope s ON c.parent_id = s.id) ");
        }

        sql.Append("SELECT i.id FROM LibraryItems i");
        if (match is not null)
        {
            sql.Append(System.Globalization.CultureInfo.InvariantCulture, $" LEFT JOIN (SELECT d.item_id AS item_id, {ItemQuerySql.RankExpression} AS rank FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid WHERE ItemSearch MATCH $q) h ON h.item_id = i.id");
            p.Add(("$q", match));
        }
        else if (sort == ItemSortField.Relevance)
        {
            sql.Append(" LEFT JOIN (SELECT NULL AS item_id, NULL AS rank) h ON 0");
        }

        sql.Append(q.Trashed ? " WHERE i.trashed_utc IS NOT NULL" : " WHERE i.trashed_utc IS NULL");
        if (hasText)
        {
            var conditions = new List<string>();
            if (match is not null)
            {
                conditions.Add("h.item_id IS NOT NULL");
            }

            conditions.Add("instr(i.sort_name, $needle) > 0");
            p.Add(("$needle", needle));
            sql.Append(" AND (").Append(string.Join(" OR ", conditions)).Append(')');
        }

        if (q.Storage != StoragePresence.None)
        {
            sql.Append(" AND (i.storage_presence & $sp) = $sp");
            p.Add(("$sp", (int)q.Storage));
        }

        if (q.FavoritesOnly)
        {
            sql.Append(" AND i.is_favorite = 1");
        }

        if (q.CollectionId is { } col)
        {
            sql.Append(q.IncludeSubcollections
                ? " AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id IN (SELECT id FROM scope))"
                : " AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id = $col)");
            p.Add(("$col", col.ToString("D")));
        }

        if (q.TagId is { } tag)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM ItemTags it WHERE it.item_id = i.id AND it.tag_id = $tag)");
            p.Add(("$tag", tag.ToString("D")));
        }

        if (q.SourceId is { } src)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM FileLocations fl WHERE fl.item_id = i.id AND fl.kind = 2 AND fl.source_id = $src)");
            p.Add(("$src", src.ToString("D")));
        }

        if (q.Kind is { } kind)
        {
            var list = string.Join(", ", (kind == FileKind.Other ? FileKinds.AllKnownExtensions : FileKinds.ExtensionsOf(kind)).Select(e => "'" + e + "'"));
            sql.Append(kind == FileKind.Other ? $" AND i.extension NOT IN ({list})" : $" AND i.extension IN ({list})");
        }

        if (q.MinSizeBytes is { } min)
        {
            sql.Append(" AND i.size_bytes >= $min");
            p.Add(("$min", min));
        }

        if (q.MaxSizeBytes is { } max)
        {
            sql.Append(" AND i.size_bytes < $max");
            p.Add(("$max", max));
        }

        if (q.AddedWithinDays is { } days)
        {
            sql.Append(" AND i.added_utc >= $from");
            p.Add(("$from", _lib.Clock.UtcNow.AddDays(-days).ToUnixTimeMilliseconds()));
        }

        var column = sort switch
        {
            ItemSortField.Name => "i.sort_name",
            ItemSortField.Added => "i.added_utc",
            ItemSortField.Size => "i.size_bytes",
            _ => "coalesce(h.rank, 0.0)",
        };
        var direction = sort != ItemSortField.Relevance && q.Descending ? "DESC" : "ASC";
        sql.Append(System.Globalization.CultureInfo.InvariantCulture, $" ORDER BY {column} {direction}, i.id {direction}");

        using var c = _lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = sql.ToString();
        foreach (var (name, value) in p)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        var ids = new List<string>();
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            ids.Add(r.GetString(0));
        }

        return ids;
    }

    private static Dictionary<Guid, long> GroupCounts(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        var result = new Dictionary<Guid, long>();
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            result[Guid.Parse(r.GetString(0))] = r.GetInt64(1);
        }

        return result;
    }

    private static T Scalar<T>(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return (T)command.ExecuteScalar()!;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
