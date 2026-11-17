using System.Text.RegularExpressions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>
/// Phase 12: the batched search-index rebuild (audit AUD-021), the name trigram table (ADR-087) and its upgrade backfill.
/// </summary>
public partial class SearchIndexRebuildTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long Scalar(TestLibrary lib, string sql)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Exec(TestLibrary lib, string sql)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static async Task<string[]> Names(TestLibrary lib, ItemQuery query) =>
        (await lib.Catalog.QueryItemsAsync(query with { PageSize = 500 }, Ct)).Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal).ToArray();

    private static async Task<TestLibrary> SampleAsync(int count = 25)
    {
        var lib = await TestLibrary.CreateAsync();
        for (var i = 0; i < count; i++)
        {
            await lib.AddReferencedAsync($"{(i % 2 == 0 ? "yıllık-rapor" : "tatil")}-{i:D3}.{(i % 3 == 0 ? "pdf" : "jpg")}", description: i % 5 == 0 ? "fatura açıklaması" : null);
        }

        return lib;
    }

    [Fact]
    public void The_recreated_tables_match_the_migration_definitions()
    {
        static string Normalize(string sql) => WhiteSpace().Replace(sql, " ").Replace("( ", "(", StringComparison.Ordinal).Replace(" )", ")", StringComparison.Ordinal).Trim().TrimEnd(';');
        var all = string.Join('\n', EmbeddedMigrations.All.Select(m => m.Sql));
        var itemSearch = Regex.Match(all, @"CREATE VIRTUAL TABLE ItemSearch USING fts5 \((.|\n)*?\);").Value;
        var trigram = Regex.Match(all, @"CREATE VIRTUAL TABLE ItemNameTrigram USING fts5 \(.*?\);").Value;
        Assert.Equal(Normalize(itemSearch), Normalize(SearchIndexWriter.ItemSearchDefinition));
        Assert.Equal(Normalize(trigram), Normalize(SearchIndexWriter.TrigramDefinition));
    }

    [Fact]
    public async Task A_new_library_has_a_complete_name_index_kept_in_step_with_writes()
    {
        using var lib = await SampleAsync();
        Assert.True((await lib.Get<ISearchIndexMaintenance>().GetStateAsync(Ct)).TrigramReady);
        Assert.Equal(Scalar(lib, "SELECT count(*) FROM IndexDocuments"), Scalar(lib, "SELECT count(*) FROM ItemNameTrigram"));

        var item = await lib.AddReferencedAsync("Sözleşme-İmza.pdf");
        await lib.Catalog.RenameAsync(item.Id, "Kira Sözleşmesi.pdf", Ct);
        Assert.Equal(Scalar(lib, "SELECT count(*) FROM IndexDocuments"), Scalar(lib, "SELECT count(*) FROM ItemNameTrigram"));
        Assert.Equal(["Kira Sözleşmesi.pdf"], await Names(lib, new ItemQuery { Text = "sözleş" }));
        Assert.Empty(await Names(lib, new ItemQuery { Where = SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = "imza" }) })); // the old name is gone (the path still has it)
        var report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.DoesNotContain(report.Findings, f => f.Check == "search_index");
    }

    [Fact]
    public async Task The_batched_rebuild_restores_every_result()
    {
        using var lib = await SampleAsync(2500); // more than two rebuild batches
        var queries = new[] { new ItemQuery { Text = "rapor" }, new ItemQuery { Text = "fatura" }, new ItemQuery { Text = "-01" }, new ItemQuery { Text = "ta" } };
        var before = new List<long>();
        foreach (var q in queries)
        {
            before.Add(await lib.Catalog.CountItemsAsync(q, Ct));
        }

        Exec(lib, "DELETE FROM ItemSearch WHERE rowid % 3 = 0"); // damage: a third of the full-text rows lost
        Assert.NotEqual(before[1], await lib.Catalog.CountItemsAsync(queries[1], Ct));

        var indexed = await lib.Search.RebuildIndexAsync(Ct);

        Assert.Equal(2500, indexed);
        for (var i = 0; i < queries.Length; i++)
        {
            Assert.Equal(before[i], await lib.Catalog.CountItemsAsync(queries[i], Ct));
        }

        var state = await lib.Get<ISearchIndexMaintenance>().GetStateAsync(Ct);
        Assert.True(state.TrigramReady);
        Assert.False(state.RebuildInProgress);
        Assert.Equal(2500, Scalar(lib, "SELECT count(*) FROM ItemNameTrigram"));
    }

    [Fact]
    public async Task An_unfinished_rebuild_is_reported_keeps_name_search_complete_and_lets_others_write()
    {
        using var lib = await SampleAsync(30);
        var index = lib.Get<ISearchIndexMaintenance>();
        await index.BeginRebuildAsync(Ct);
        var after = await index.IndexBatchAsync(null, 10, Ct);
        Assert.NotNull(after);

        var state = await index.GetStateAsync(Ct);
        Assert.True(state.RebuildInProgress);
        Assert.False(state.TrigramReady);
        Assert.Equal(10, state.Documents);
        // Name matches never depend on the full-text tables (name-index scan while the trigram table is incomplete).
        Assert.Equal(15, (await Names(lib, new ItemQuery { Text = "rapor" })).Length);
        var report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.Contains(report.Findings, f => f.Check == "search_index");

        // A writer is not blocked between batches (AUD-021): rename and add while the rebuild is unfinished.
        var item = await lib.AddReferencedAsync("yeni-belge.pdf");
        await lib.Catalog.RenameAsync(item.Id, "yeni-sözleşme.pdf", Ct);

        while (await index.IndexBatchAsync(after, 10, Ct) is { } next)
        {
            after = next;
        }

        await index.CompleteAsync(Ct);
        Assert.Equal(["yeni-sözleşme.pdf"], await Names(lib, new ItemQuery { Text = "sözleşme" }));
        Assert.Equal(31, Scalar(lib, "SELECT count(*) FROM IndexDocuments"));
        Assert.Equal(31, Scalar(lib, "SELECT count(*) FROM ItemNameTrigram"));
        report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.DoesNotContain(report.Findings, f => f.Check == "search_index");
    }

    [Fact]
    public async Task The_rebuild_job_can_be_paused_and_resumes_from_its_checkpoint()
    {
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions());
        for (var i = 0; i < 3500; i++)
        {
            await lib.AddReferencedAsync($"belge-{i:D4}.pdf");
        }

        var scheduler = lib.Get<JobScheduler>();
        var job = (await scheduler.EnqueueAsync(JobRequests.RebuildSearchIndex(), Ct)).Job;
        await scheduler.PauseAsync(job.Id, Ct); // before it starts: Pending -> Paused
        await scheduler.StartAsync(Ct);
        Assert.Equal(JobState.Paused, (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!.State);

        await scheduler.ResumeAsync(job.Id, Ct);
        var done = await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(3500, Scalar(lib, "SELECT count(*) FROM IndexDocuments"));
        Assert.True((await lib.Get<ISearchIndexMaintenance>().GetStateAsync(Ct)).TrigramReady);
        Assert.Single(await Names(lib, new ItemQuery { Text = "belge-1234" }));
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task The_name_index_backfill_fills_missing_rows_and_results_never_change()
    {
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(),
            new ScriptedJobHandler(JobKind.CacheMaintenance, new JobTraits(JobResourceClass.Cpu), _ => Task.FromResult(JobOutcome.Empty)));
        for (var i = 0; i < 40; i++)
        {
            await lib.AddReferencedAsync($"{(i % 2 == 0 ? "İstanbul" : "ıslak")}-{i:D2}.jpg");
        }

        var expected = await Names(lib, new ItemQuery { Text = "stanb" });
        // The state right after the schema 6 upgrade of an existing library: no trigram rows, marked pending.
        Exec(lib, "DELETE FROM ItemNameTrigram");
        Exec(lib, "UPDATE Settings SET value = 'pending' WHERE key = 'search.trigram.state'");
        Assert.Equal(expected, await Names(lib, new ItemQuery { Text = "stanb" })); // name-index scan meanwhile

        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var planner = new ArchiveX.Application.Integrity.MaintenancePlanner(scheduler, lib.Get<IJobStore>(), lib.Get<ArchiveX.Application.Integrity.IIntegrityStore>(),
            lib.Get<IDatabaseHealth>(), lib.Clock, lib.Get<ISearchIndexMaintenance>());
        var planned = await planner.PlanAsync(Ct);
        Assert.True(planned >= 1);
        var job = Assert.Single(await lib.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.SearchIndexRebuild }, Ct));
        var done = await scheduler.WaitAsync(job.Id);

        Assert.Equal(JobState.Completed, done.State);
        Assert.True((await lib.Get<ISearchIndexMaintenance>().GetStateAsync(Ct)).TrigramReady);
        Assert.Equal(40, Scalar(lib, "SELECT count(*) FROM ItemNameTrigram"));
        Assert.Equal(expected, await Names(lib, new ItemQuery { Text = "stanb" }));
        Assert.Equal(20, (await Names(lib, new ItemQuery { Where = SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = "ıslak" }) })).Length); // invariant casing keeps ı distinct from I (AUD-027); full-text search folds it
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task A_name_index_marked_complete_but_short_of_rows_is_reported()
    {
        using var lib = await SampleAsync(5);
        Exec(lib, "DELETE FROM ItemNameTrigram WHERE rowid IN (SELECT rowid FROM ItemNameTrigram LIMIT 2)");
        var report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.Contains(report.Findings, f => f.Check == "search_index" && f.Message.Contains("name search index", StringComparison.Ordinal));
        await lib.Search.RebuildIndexAsync(Ct);
        report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.DoesNotContain(report.Findings, f => f.Check == "search_index");
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
