using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Writes <c>EXPLAIN QUERY PLAN</c> for the exact statements the catalog runs (page + count for every filter kind) on a
/// synthetic catalog (ARCHIVEX_BENCH_PLAN_SIZE, default 100,000). Opt-in with the benchmarks; the output is the evidence
/// behind the query changes documented in docs/PERFORMANCE.md.
/// </summary>
[Trait("Category", "Benchmark")]
public class QueryPlanReport
{
    public static IEnumerable<(string Name, ItemQuery Query)> Queries()
    {
        var all = new ItemQuery();
        yield return ("all, name", all);
        yield return ("all, added desc", all with { Sort = ItemSortField.Added, Descending = true });
        yield return ("search", all with { Text = "tatil", Sort = ItemSortField.Relevance });
        yield return ("search, name sort", all with { Text = "tatil" });
        yield return ("kind image", all with { Kind = FileKind.Image });
        yield return ("favorites", all with { FavoritesOnly = true });
        yield return ("managed", all with { Storage = StoragePresence.Managed });
        yield return ("tag", all with { TagId = SyntheticCatalog.TagId(0) });
        yield return ("collection", all with { CollectionId = SyntheticCatalog.CollectionId(12) });
        yield return ("collection + sub", all with { CollectionId = SyntheticCatalog.CollectionId(0), IncludeSubcollections = true });
        yield return ("source", all with { SourceId = SyntheticCatalog.SourceId });
        yield return ("size + days", all with { MinSizeBytes = 1 << 20, MaxSizeBytes = 10 << 20, AddedWithinDays = 90 });
        yield return ("trash", all with { Trashed = true });
    }

    [Fact]
    public async Task Explain_catalog_queries()
    {
        Bench.SkipUnlessEnabled();
        var size = Environment.GetEnvironmentVariable("ARCHIVEX_BENCH_PLAN_SIZE") is { Length: > 0 } s ? int.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : 100_000;
        var (dir, _) = await SyntheticCatalog.PrepareAsync(size);
        using var _d = dir;
        var lib = await TestLibrary.CreateAsync(dir);
        try
        {
            var report = new StringBuilder();
            report.AppendLine().AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"### Query plans ({Bench.Size(size)} synthetic records, no ANALYZE statistics unless the app created them)").AppendLine();
            using var c = lib.Connections.Open();
            foreach (var (name, query) in Queries())
            {
                var (pageSql, pageParams, _, _) = SqliteLibraryCatalog.BuildPageSql(query, TestLibrary.Start);
                var (countSql, countParams) = SqliteLibraryCatalog.BuildCountSql(query, TestLibrary.Start);
                report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"**{name} — page**").AppendLine("```").Append(Explain(c, pageSql, pageParams)).AppendLine("```");
                report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"**{name} — count**").AppendLine("```").Append(Explain(c, countSql, countParams)).AppendLine("```");
            }

            var other = new (string Name, string Sql)[]
            {
                ("dashboard statistics", SqliteCatalogStatistics.Sql),
                ("tag counts", SqliteTagService.CountSql),
                ("collection counts", SqliteCollectionService.CountSql),
            };
            foreach (var (name, sql) in other)
            {
                report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"**{name}**").AppendLine("```").Append(Explain(c, sql, [])).AppendLine("```");
            }

            Bench.Line(report.ToString());
        }
        finally
        {
            lib.CloseKeepingFiles();
        }
    }

    public static string Explain(SqliteConnection c, string sql, (string, object?)[] parameters)
    {
        using var command = c.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (n, v) in parameters)
        {
            command.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        var sb = new StringBuilder();
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            sb.AppendLine(r.GetString(3));
        }

        return sb.ToString();
    }
}
