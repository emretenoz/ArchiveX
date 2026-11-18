using System.Diagnostics;
using System.Globalization;
using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 13 diagnostics (opt-in with the benchmarks): <c>EXPLAIN QUERY PLAN</c> and timings of the statements behind media
/// conditions and the analysis candidate pages, on a synthetic catalog with synthetic MediaInfo rows (ARCHIVEX_BENCH_PLAN_SIZE,
/// default 100,000). Evidence for the query shapes documented in docs/PERFORMANCE.md §16.
/// </summary>
[Trait("Category", "Benchmark")]
public class MediaQueryPlans
{
    [Fact]
    public async Task Explain_media_queries()
    {
        Bench.SkipUnlessEnabled();
        var size = Environment.GetEnvironmentVariable("ARCHIVEX_BENCH_PLAN_SIZE") is { Length: > 0 } s ? int.Parse(s, CultureInfo.InvariantCulture) : 100_000;
        var (dir, _) = await SyntheticCatalog.PrepareAsync(size);
        using var _d = dir;
        using var lib = await TestLibrary.CreateAsync(dir);
        var probeIds = (await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 20 }, TestContext.Current.CancellationToken)).Items.Select(i => i.Id).ToArray();
        var similarBefore = await TimeSimilar(lib, probeIds);
        MediaBenchmarks.FillForPlans(lib);
        var similarAfter = await TimeSimilar(lib, probeIds);
        Bench.Line(string.Create(CultureInfo.InvariantCulture, $"similar files, same 20 items: before MediaInfo rows {similarBefore:0} ms, after {similarAfter:0} ms"));
        var report = new StringBuilder();
        report.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"### Media query plans ({Bench.Size(size)})").AppendLine();
        using var c = lib.Connections.Open();
        foreach (var text in new[] { "width>=6000", "orientation:portrait", "taken:2024-05", "camera:\"cam 7\"", "media:pending" })
        {
            var q = new ItemQuery { Where = SearchSyntax.Parse(text).Expression };
            var (pageSql, pageParams, _, _) = SqliteLibraryCatalog.BuildPageSql(q, TestLibrary.Start);
            var (countSql, countParams) = SqliteLibraryCatalog.BuildCountSql(q, TestLibrary.Start);
            report.AppendLine(CultureInfo.InvariantCulture, $"**{text} — page** {Time(c, pageSql, pageParams)} ms").AppendLine("```").Append(Explain(c, pageSql, pageParams)).AppendLine("```");
            report.AppendLine(CultureInfo.InvariantCulture, $"**{text}** temp_store=MEMORY: page {WithMemoryTemp(c, () => Time(c, pageSql, pageParams))} ms, count {WithMemoryTemp(c, () => Time(c, countSql, countParams))} ms");
            static string Exists(string sql) => sql.Replace("i.id IN (SELECT m.item_id FROM MediaInfo m WHERE ", "EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = i.id AND ", StringComparison.Ordinal);
            report.AppendLine(CultureInfo.InvariantCulture, $"**{text}** EXISTS form: page {Time(c, Exists(pageSql), pageParams)} ms, count {Time(c, Exists(countSql), countParams)} ms");
            report.AppendLine(CultureInfo.InvariantCulture, $"**{text} — count** {Time(c, countSql, countParams)} ms").AppendLine("```").Append(countSql).AppendLine().Append(Explain(c, countSql, countParams)).AppendLine("```");
        }

        // Alternatives for large counts and for the visual lookup (raw SQL; decisions in docs/PERFORMANCE.md §16).
        var probe = "EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = i.id AND m.width >= 6000)";
        var alternatives = new (string Name, string Sql)[]
        {
            ("count probe, size-index walk", $"SELECT count(*) FROM LibraryItems i WHERE i.trashed_utc IS NULL AND {probe}"),
            ("count probe, id-order walk", $"SELECT count(*) FROM LibraryItems i INDEXED BY sqlite_autoindex_LibraryItems_1 WHERE +i.trashed_utc IS NULL AND {probe}"),
            ("count from MediaInfo side, id order", "SELECT count(*) FROM MediaInfo m INDEXED BY sqlite_autoindex_MediaInfo_1 CROSS JOIN LibraryItems i ON i.id = m.item_id WHERE m.width >= 6000 AND i.trashed_utc IS NULL"),
            ("combined range set (taken one month)", "SELECT count(*) FROM (SELECT item_id FROM MediaInfo m WHERE m.taken_local >= 1714521600000 AND m.taken_local < 1717200000000 LIMIT 50001)"),
            ("visual lookup, state via index", "SELECT count(*) FROM MediaInfo WHERE state = 0 AND rowid IN (SELECT rowid FROM MediaInfo WHERE pband0 IN (1,2,3))"),
            ("visual lookup, +state", "SELECT count(*) FROM MediaInfo WHERE +state = 0 AND rowid IN (SELECT rowid FROM MediaInfo WHERE pband0 IN (1,2,3))"),
        };
        foreach (var (name, sql) in alternatives)
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"**{name}** {Time(c, sql, [])} ms / cache 64 MiB {WithCache(c, () => Time(c, sql, []))} ms").AppendLine("```").Append(Explain(c, sql, [])).AppendLine("```");
        }

        var candidates = $"""
            SELECT i.id, i.extension, m.stamp FROM LibraryItems i LEFT JOIN MediaInfo m ON m.item_id = i.id
            WHERE i.id > $after AND i.trashed_utc IS NULL AND i.extension IN ({SqliteMediaCatalog.MediaExtensionList}) ORDER BY i.id LIMIT 48
            """;
        report.AppendLine(CultureInfo.InvariantCulture, $"**candidates page** {Time(c, candidates, [("$after", "")])} ms").AppendLine("```").Append(Explain(c, candidates, [("$after", "")])).AppendLine("```");
        Bench.Line(report.ToString());
    }

    private static async Task<double> TimeSimilar(TestLibrary lib, Guid[] ids)
    {
        var service = lib.Get<ArchiveX.Application.Search.ISimilarItemsService>();
        foreach (var id in ids)
        {
            await service.FindAsync(id, TestContext.Current.CancellationToken);
        }

        var watch = Stopwatch.StartNew();
        foreach (var id in ids)
        {
            await service.FindAsync(id, TestContext.Current.CancellationToken);
        }

        return watch.Elapsed.TotalMilliseconds;
    }

    private static string WithCache(SqliteConnection c, Func<string> run)
    {
        using (var p = c.CreateCommand()) { p.CommandText = "PRAGMA cache_size = -65536"; p.ExecuteNonQuery(); }
        run(); // warm
        try { return run(); }
        finally { using var q = c.CreateCommand(); q.CommandText = "PRAGMA cache_size = -2000"; q.ExecuteNonQuery(); }
    }

    private static string WithMemoryTemp(SqliteConnection c, Func<string> run)
    {
        using (var p = c.CreateCommand()) { p.CommandText = "PRAGMA temp_store = MEMORY"; p.ExecuteNonQuery(); }
        try { return run(); }
        finally { using var q = c.CreateCommand(); q.CommandText = "PRAGMA temp_store = DEFAULT"; q.ExecuteNonQuery(); }
    }

    private static string Time(SqliteConnection c, string sql, IReadOnlyList<(string, object?)> parameters)
    {
        using var cmd = Command(c, sql, parameters);
        var watch = Stopwatch.StartNew();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
            }
        }

        return watch.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static string Explain(SqliteConnection c, string sql, IReadOnlyList<(string, object?)> parameters)
    {
        using var cmd = Command(c, "EXPLAIN QUERY PLAN " + sql, parameters);
        using var r = cmd.ExecuteReader();
        var sb = new StringBuilder();
        while (r.Read())
        {
            sb.Append(r.GetInt64(1)).Append(' ').AppendLine(r.GetString(3));
        }

        return sb.ToString();
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, IReadOnlyList<(string, object?)> parameters)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in parameters)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        return cmd;
    }
}
