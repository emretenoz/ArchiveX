using ArchiveX.Application.Automation;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Integration.Tests.Automation;

/// <summary>A real library (SQLite, migrations, job engine, production automation services) for Phase 14 tests.</summary>
internal sealed class AutomationKit : IAsyncDisposable
{
    private AutomationKit(TestLibrary library)
    {
        Library = library;
    }

    public TestLibrary Library { get; private set; }

    public JobScheduler Scheduler => Library.Get<JobScheduler>();

    public AutomationService Service => Library.Get<AutomationService>();

    public IAutomationStore Store => Library.Get<IAutomationStore>();

    public AutomationRunJobHandler RunHandler => Library.Get<AutomationRunJobHandler>();

    public AutomationRevertJobHandler RevertHandler => Library.Get<AutomationRevertJobHandler>();

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<AutomationKit> CreateAsync(TestDirectory? directory = null, Action<IServiceCollection>? configure = null, bool start = true)
    {
        var library = await JobTestKit.CreateAsync(directory ?? new TestDirectory(), JobTestKit.FastOptions(), configure);
        var kit = new AutomationKit(library);
        if (start)
        {
            await kit.Scheduler.StartAsync(Ct);
        }

        return kit;
    }

    /// <summary>Simulates a crash: the process "ends" without stopping the job engine; the next open reconciles.</summary>
    public async Task<AutomationKit> CrashAndReopenAsync(Action<IServiceCollection>? configure = null, bool start = true)
    {
        var directory = Library.Directory;
        Library.CloseKeepingFiles(); // synchronous provider teardown = forced termination: running rows stay Running
        Library = await JobTestKit.CreateAsync(directory, JobTestKit.FastOptions(), configure);
        if (start)
        {
            await Scheduler.StartAsync(Ct);
        }

        return this;
    }

    public async Task<List<LibraryItem>> AddItemsAsync(int count, Func<int, string> name)
    {
        var items = new List<LibraryItem>(count);
        for (var i = 0; i < count; i++)
        {
            items.Add(await Library.AddReferencedAsync(name(i)));
        }

        return items;
    }

    public static SearchExpression NameContains(string text) => SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = text });

    public static SearchExpression Ext(string ext) => SearchExpression.Of(new SearchTerm(SearchField.Extension, SearchComparison.Equals) { Text = ext });

    public static SearchExpression HasTag(Guid tag) => SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = tag });

    public Task<AutomationRule> RuleAsync(string name, SearchExpression condition, AutomationTriggers triggers = AutomationTriggers.None, bool enabled = false, params AutomationAction[] actions) =>
        Service.CreateRuleAsync(new AutomationRuleDraft(name, condition, actions) { Triggers = triggers, IsEnabled = enabled }, Ct);

    public async Task<AutomationRun> PreviewAsync(params Guid[] rules) => await WaitRunAsync(await Service.PreviewAsync(rules.Length == 0 ? null : rules, Ct));

    public async Task<AutomationRun> RunAsync(Guid? preview, params Guid[] rules) => await WaitRunAsync(await Service.RunAsync(rules.Length == 0 ? null : rules, preview, Ct));

    public async Task<AutomationRun> WaitRunAsync(AutomationStartResult start)
    {
        Assert.Equal(AutomationStartStatus.Started, start.Status);
        var job = await Scheduler.WaitAsync(start.Job!.Id);
        Assert.Equal(JobState.Completed, job.State);
        return (await Store.GetRunAsync(start.Run!.Id, Ct))!;
    }

    public async Task<AutomationRun> RevertAsync(Guid run)
    {
        var job = await Service.RevertAsync(run, Ct);
        var settled = await Scheduler.WaitAsync(job.Job.Id);
        Assert.Equal(JobState.Completed, settled.State);
        return (await Store.GetRunAsync(run, Ct))!;
    }

    public async Task<List<AutomationChangeRecord>> ChangesAsync(Guid run)
    {
        var all = new List<AutomationChangeRecord>();
        long? after = null;
        do
        {
            var page = await Store.ListChangesAsync(run, after, 500, Ct);
            all.AddRange(page.Items);
            after = page.NextAfterSeq;
        }
        while (after is not null);
        return all;
    }

    public async Task<List<AutomationConflictRecord>> ConflictsAsync(Guid run)
    {
        var all = new List<AutomationConflictRecord>();
        long? after = null;
        do
        {
            var page = await Store.ListConflictsAsync(run, after, 500, Ct);
            all.AddRange(page.Items);
            after = page.NextAfterSeq;
        }
        while (after is not null);
        return all;
    }

    /// <summary>Every fact a rule can change (tags, manual memberships with their times, favorites, search documents), as sorted text.</summary>
    public string Snapshot()
    {
        using var c = Library.Connections.Open();
        var lines = new List<string>();
        void Read(string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                lines.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            }
        }

        Read("SELECT 'tag', item_id, tag_id FROM ItemTags ORDER BY 2, 3");
        Read("SELECT 'member', collection_id, item_id, added_utc FROM CollectionItems ORDER BY 2, 3");
        Read("SELECT 'fav', id, is_favorite FROM LibraryItems ORDER BY 2");
        Read("SELECT 'doc', d.item_id, s.tags, s.collections FROM IndexDocuments d JOIN ItemSearch s ON s.rowid = d.doc_id ORDER BY 2");
        return string.Join("\n", lines);
    }

    public long Scalar(string sql)
    {
        using var c = Library.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public void Exec(string sql, params (string, object?)[] p)
    {
        using var c = Library.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
        await Scheduler.DisposeAsync();
        Library.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
