using ArchiveX.Application.Automation;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static ArchiveX.Integration.Tests.Automation.AutomationKit;

namespace ArchiveX.Integration.Tests.Automation;

/// <summary>
/// Phase 14 triggers: a completed scan or import runs the enabled rules with that trigger on exactly the items of that folder or
/// import, once per event (durable key), never for events before the rule was enabled, never because of another run.
/// </summary>
public class AutomationTriggerTests
{
    private static Task<AutomationKit> CreateWithScansAsync(TestDirectory? dir = null) =>
        CreateAsync(dir, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            ArchiveX.Storage.DependencyInjection.AddArchiveXStorage(s);
        });

    private static async Task<JobRecord> ScanAsync(AutomationKit kit, Source source)
    {
        var job = await kit.Scheduler.EnqueueAsync(JobRequests.Scan(source.Id, source.DisplayName), Ct);
        var settled = await kit.Scheduler.WaitAsync(job.Job.Id);
        Assert.Equal(JobState.Completed, settled.State);
        return settled;
    }

    private static async Task<List<AutomationRun>> RunsAsync(AutomationKit kit) => [.. await kit.Store.ListRunsAsync(100, null, Ct)];

    private static async Task WaitRunsFinishedAsync(AutomationKit kit, int count)
    {
        await kit.Library.Get<AutomationCoordinator>().IdleAsync();
        await JobTestKit.WaitUntilAsync(async () => (await RunsAsync(kit)) is { } runs && runs.Count == count && runs.All(r => r.IsFinished));
    }

    [Fact]
    public async Task A_completed_scan_runs_the_scan_rules_on_that_folder_once()
    {
        await using var kit = await CreateWithScansAsync();
        var folder = kit.Library.Directory.Combine("Arşiv");
        HybridFixture.WriteFile(Path.Combine(folder, "fatura.pdf"), 10, 1);
        HybridFixture.WriteFile(Path.Combine(folder, "tatil.jpg"), 10, 2);
        var outside = await kit.Library.AddReferencedAsync("başka.pdf"); // matches the condition, but is not in the folder
        var source = await kit.Library.Get<ISourceService>().RegisterAsync(folder, null, Ct);
        var tag = await kit.Library.Tags.CreateAsync("PDF", null, Ct);
        await kit.RuleAsync("pdf", Ext("pdf"), AutomationTriggers.AfterScan, enabled: true, new AutomationAction(AutomationActionKind.AddTag, tag.Id));
        await kit.RuleAsync("disabled", Ext("jpg"), AutomationTriggers.AfterScan, enabled: false, new AutomationAction(AutomationActionKind.SetFavorite));
        await kit.RuleAsync("import only", Ext("jpg"), AutomationTriggers.AfterImport, enabled: true, new AutomationAction(AutomationActionKind.SetFavorite));
        var coordinator = kit.Library.Get<AutomationCoordinator>();
        coordinator.Start();

        var scan = await ScanAsync(kit, source);
        await WaitRunsFinishedAsync(kit, 1);

        var run = Assert.Single(await RunsAsync(kit));
        Assert.Equal(AutomationTriggerKind.Scan, run.Trigger);
        Assert.Equal(scan.Id, run.TriggerJobId);
        Assert.Equal(source.Id, run.Scope.SourceId);
        Assert.Equal("pdf", Assert.Single(run.Rules).Name);
        Assert.Equal(1, run.Changes);
        Assert.Empty(await kit.Library.Tags.GetTagsForItemAsync(outside.Id, Ct));
        Assert.Equal(0, kit.Scalar("SELECT count(*) FROM LibraryItems WHERE is_favorite = 1"));

        // The same event again (duplicate signal, retry, start-up catch-up): the same run, nothing applied twice.
        var same = await kit.Service.QueueTriggeredAsync(scan, Ct);
        Assert.Equal(run.Id, same!.Id);
        Assert.Equal(0, await kit.Service.CatchUpTriggersAsync(Ct));
        Assert.Single(await RunsAsync(kit));

        // A run's own completion never triggers another run (no feedback loop); a second scan is a new event.
        await ScanAsync(kit, source);
        await WaitRunsFinishedAsync(kit, 2);
        Assert.Equal(0, (await RunsAsync(kit))[0].Changes);
        coordinator.Dispose();
    }

    [Fact]
    public async Task Missed_triggers_are_caught_up_at_start_but_never_retroactively()
    {
        using var dir = new TestDirectory();
        await using var kit = await CreateWithScansAsync(dir);
        var folder = dir.Combine("Klasör");
        HybridFixture.WriteFile(Path.Combine(folder, "a.txt"), 5, 1);
        var source = await kit.Library.Get<ISourceService>().RegisterAsync(folder, null, Ct);
        var tag = await kit.Library.Tags.CreateAsync("T", null, Ct);

        // A scan that finished before the rule existed is never processed.
        await ScanAsync(kit, source);
        kit.Library.Clock.UtcNow = kit.Library.Clock.UtcNow.AddMinutes(1);
        await kit.RuleAsync("r", Ext("txt"), AutomationTriggers.AfterScan, enabled: true, new AutomationAction(AutomationActionKind.AddTag, tag.Id));
        Assert.Equal(0, await kit.Service.CatchUpTriggersAsync(Ct));

        // A scan that finished while the coordinator was not listening (crash right after completion) is caught up once.
        kit.Library.Clock.UtcNow = kit.Library.Clock.UtcNow.AddMinutes(1);
        var missed = await ScanAsync(kit, source);
        Assert.Empty(await RunsAsync(kit));
        Assert.Equal(1, await kit.Service.CatchUpTriggersAsync(Ct));
        Assert.Equal(0, await kit.Service.CatchUpTriggersAsync(Ct));
        await WaitRunsFinishedAsync(kit, 1);
        var run = Assert.Single(await RunsAsync(kit));
        Assert.Equal(missed.Id, run.TriggerJobId);
        Assert.Equal(1, run.Changes);

        // Older than the catch-up window: ignored.
        kit.Library.Clock.UtcNow = kit.Library.Clock.UtcNow.AddMinutes(1);
        await ScanAsync(kit, source);
        kit.Library.Clock.UtcNow = kit.Library.Clock.UtcNow + AutomationService.TriggerCatchUpWindow + TimeSpan.FromHours(1);
        Assert.Equal(0, await kit.Service.CatchUpTriggersAsync(Ct));
    }

    [Fact]
    public async Task A_completed_import_runs_the_import_rules_on_the_imported_items_only()
    {
        await using var kit = await CreateWithScansAsync();
        var before = await kit.Library.AddReferencedAsync("eski.png");
        var files = new List<ImportBatchFile>();
        for (var i = 0; i < 3; i++)
        {
            var path = kit.Library.Directory.Combine("gelen", $"yeni{i}.png");
            HybridFixture.WriteFile(path, 100, 10 + i);
            files.Add(new ImportBatchFile(path));
        }

        var tag = await kit.Library.Tags.CreateAsync("Gelen", null, Ct);
        await kit.RuleAsync("import", Ext("png"), AutomationTriggers.AfterImport, enabled: true, new AutomationAction(AutomationActionKind.AddTag, tag.Id));
        kit.Library.Get<AutomationCoordinator>().Start();

        var job = await kit.Scheduler.EnqueueAsync(JobRequests.Import(files, "3 files"), Ct);
        Assert.Equal(JobState.Completed, (await kit.Scheduler.WaitAsync(job.Job.Id)).State);
        await WaitRunsFinishedAsync(kit, 1);

        var run = Assert.Single(await RunsAsync(kit));
        Assert.Equal(AutomationTriggerKind.Import, run.Trigger);
        Assert.Equal(job.Job.Id, run.Scope.ImportJobId);
        Assert.Equal(3, run.Changes);
        Assert.Empty(await kit.Library.Tags.GetTagsForItemAsync(before.Id, Ct));
        Assert.All(files, f => File.Exists(f.Path)); // the import only read the originals; the rule touched none
    }
}
