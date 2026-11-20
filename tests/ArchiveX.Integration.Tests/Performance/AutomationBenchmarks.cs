using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Integration.Tests.Automation;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 14 measurements (opt-in, ARCHIVEX_BENCH=1; 500k/1M with ARCHIVEX_STRESS=1) on the Phase 8 synthetic catalogs: upgrade to
/// schema 9, dry run, real run and undo of a broad rule, a selective rule, two conflicting rules, search latency while a run
/// writes, history and journal paging, start-up reconciliation, schedule dispatch and watcher-event coalescing.
/// </summary>
[Trait("Category", "Benchmark")]
public class AutomationBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> Sizes() => [.. Bench.Sizes()];

    private static string N(double v) => v.ToString("N0", CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Automation_at_scale(int items)
    {
        Bench.SkipUnlessEnabled();
        Bench.CurrentItems = items;
        var label = Bench.Size(items);
        Bench.Header($"Automation engine — {label} items ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _d = dir;
        var watchers = new ScriptedWatcherFactory();
        var open = Stopwatch.StartNew();
        var lib = await TestLibrary.CreateAsync(dir, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            s.Replace(ServiceDescriptor.Singleton(new JobSchedulerOptions { IdlePollInterval = TimeSpan.FromMilliseconds(20) }));
            s.Replace(ServiceDescriptor.Singleton<IDirectoryWatcherFactory>(watchers));
            s.Replace(ServiceDescriptor.Singleton(new AutomationMonitorOptions { ReconcileInterval = TimeSpan.Zero, StartupDelay = TimeSpan.Zero, Zone = () => TimeZoneInfo.Utc }));
        });
        open.Stop();
        try
        {
            Bench.Line($"| {label} | open + upgrade to schema {lib.Database.SchemaVersion} (pre-migration backup included) | {open.ElapsedMilliseconds} | | | | |");
            var scheduler = lib.Get<JobScheduler>();
            await scheduler.StartAsync(Ct);
            var service = lib.Get<AutomationService>();
            var store = lib.Get<IAutomationStore>();
            var tag = await lib.Tags.CreateAsync("Otomatik", null, Ct);
            var collection = await lib.Collections.CreateAsync("Otomatik koleksiyon", null, null, Ct);
            var broad = await service.CreateRuleAsync(new AutomationRuleDraft("broad", SearchExpression.Of(new SearchTerm(SearchField.Kind, SearchComparison.Equals) { Number = (long)FileKind.Image }),
                [new AutomationAction(AutomationActionKind.AddTag, tag.Id), new AutomationAction(AutomationActionKind.AddToCollection, collection.Id)]), Ct);

            async Task<(AutomationRun Run, double Ms, long PeakMiB)> TimedAsync(Func<Task<AutomationStartResult>> start)
            {
                var watch = Stopwatch.StartNew();
                var result = await start();
                Assert.Equal(AutomationStartStatus.Started, result.Status);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                cts.CancelAfter(TimeSpan.FromHours(1));
                var job = await scheduler.WaitForSettledAsync(result.Job!.Id, cts.Token);
                watch.Stop();
                Assert.Equal(JobState.Completed, job.State);
                return ((await store.GetRunAsync(result.Run!.Id, Ct))!, watch.Elapsed.TotalMilliseconds, Bench.PeakWorkingSetMiB());
            }

            void Row(string scenario, double ms, string result) =>
                Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | {scenario} | {ms:F0} | | | | {result} |"));

            var (dry, dryMs, dryPeak) = await TimedAsync(() => service.PreviewAsync([broad.Id], Ct));
            Row("dry run, broad rule (type:image → tag + collection)", dryMs,
                $"{N(dry.ItemsMatched)} matched, {N(dry.Changes)} planned, {N(dry.Changes / (dryMs / 1000))} changes/s, peak WS {dryPeak} MiB");

            // Search latency while a real run writes (the run commits 500-item batches in short transactions).
            var searches = new List<double>();
            var realTask = TimedAsync(() => service.RunAsync(null, dry.Id, Ct));
            var catalog = lib.Catalog;
            while (!realTask.IsCompleted)
            {
                var w = Stopwatch.StartNew();
                await catalog.QueryItemsAsync(new ItemQuery { Text = "rapor", PageSize = 100 }, Ct);
                searches.Add(w.Elapsed.TotalMilliseconds);
                await Task.Delay(50, Ct);
            }

            var (real, realMs, realPeak) = await realTask;
            Row("real run of the dry run (applied + journal + search documents)", realMs,
                $"{N(real.Changes)} applied, {N(real.Changes / (realMs / 1000))} changes/s, matches dry run: {real.MatchesPreview}, peak WS {realPeak} MiB");
            if (searches.Count > 0)
            {
                searches.Sort();
                Row("text search \"rapor\" while the run writes (p50 / p95 / max)", searches[searches.Count / 2],
                    string.Create(CultureInfo.InvariantCulture, $"p95 {searches[(int)(searches.Count * 0.95)]:F0} ms, max {searches[^1]:F0} ms over {searches.Count} searches"));
            }

            var idle = await Bench.MeasureAsync(label, "text search \"rapor\" idle (same query)", 10, async _ =>
            {
                await catalog.QueryItemsAsync(new ItemQuery { Text = "rapor", PageSize = 100 }, Ct);
                return null;
            });

            await Bench.MeasureAsync(label, "history: newest 50 runs", 10, async _ => (await store.ListRunsAsync(50, null, Ct)).Count.ToString(CultureInfo.InvariantCulture));
            var lastSeq = Math.Max(0, real.Changes - 50);
            await Bench.MeasureAsync(label, "journal page of 100 (first) / (last, keyset)", 10, async i =>
                (await store.ListChangesAsync(real.Id, i % 2 == 0 ? null : lastSeq, 100, Ct)).Items.Count.ToString(CultureInfo.InvariantCulture));

            var again = await TimedAsync(() => service.RunAsync([broad.Id], null, Ct));
            Row("same rule again (everything already satisfied)", again.Ms, $"{N(again.Run.Changes)} changes, {N(again.Run.Satisfied)} satisfied");

            var watchRevert = Stopwatch.StartNew();
            var revert = await service.RevertAsync(real.Id, Ct);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                cts.CancelAfter(TimeSpan.FromHours(1));
                Assert.Equal(JobState.Completed, (await scheduler.WaitForSettledAsync(revert.Job.Id, cts.Token)).State);
            }

            watchRevert.Stop();
            var reverted = (await store.GetRunAsync(real.Id, Ct))!;
            Row("undo of the real run", watchRevert.Elapsed.TotalMilliseconds,
                $"{N(reverted.Reverted)} restored, {N(reverted.Reverted / watchRevert.Elapsed.TotalSeconds)} changes/s, state {reverted.RevertState}, peak WS {Bench.PeakWorkingSetMiB()} MiB");

            var selective = await service.CreateRuleAsync(new AutomationRuleDraft("selective",
                SearchExpression.All(SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = SyntheticCatalog.TagId(1) }),
                    SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = "rapor" })),
                [new AutomationAction(AutomationActionKind.SetFavorite)]), Ct);
            var sel = await TimedAsync(() => service.PreviewAsync([selective.Id], Ct));
            Row("dry run, selective rule (tag AND name contains)", sel.Ms, $"{N(sel.Run.ItemsMatched)} matched, {N(sel.Run.Changes)} planned");

            var opposite = await service.CreateRuleAsync(new AutomationRuleDraft("opposite",
                SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = "a" }),
                [new AutomationAction(AutomationActionKind.RemoveFromCollection, collection.Id), new AutomationAction(AutomationActionKind.RemoveTag, tag.Id)]), Ct);
            var conflict = await TimedAsync(() => service.PreviewAsync([broad.Id, opposite.Id], Ct));
            Row("dry run, two conflicting rules", conflict.Ms,
                $"{N(conflict.Run.ItemsMatched)} matched, {N(conflict.Run.Changes)} planned, {N(conflict.Run.Conflicts)} conflicts ({N(Math.Min(conflict.Run.Conflicts, SqliteConflictCap))} rows kept)");

            var reconcile = Stopwatch.StartNew();
            var reconciled = await service.ReconcileRunsAsync(Ct);
            var caught = await service.CatchUpTriggersAsync(Ct);
            reconcile.Stop();
            Row("start-up: reconcile runs + trigger catch-up", reconcile.Elapsed.TotalMilliseconds, $"{reconciled} reconciled, {caught} caught up");

            var monitor = lib.Get<AutomationMonitor>();
            var folder = dir.Combine("izlenen");
            Directory.CreateDirectory(folder);
            var watched = await lib.Get<Application.Sources.ISourceService>().RegisterAsync(folder, null, Ct);
            await lib.Get<Application.Sources.SourceStorageService>().CheckAsync(watched.Id, queueScanOnReconnect: false, Ct);
            for (var s = 0; s < ScanSchedule.MaxSchedules; s++)
            {
                await store.SaveScheduleAsync(new ScanSchedule
                {
                    Id = Guid.CreateVersion7(), Kind = ScanScheduleKind.Interval, IntervalMinutes = 15, IsEnabled = true, SourceId = watched.Id,
                    CreatedUtc = lib.Clock.UtcNow.AddDays(-1), ModifiedUtc = lib.Clock.UtcNow.AddDays(-1),
                }, Ct);
            }

            var tick = Stopwatch.StartNew();
            await monitor.TickAsync(startup: true, Ct);
            tick.Stop();
            Row($"schedule dispatch: {ScanSchedule.MaxSchedules} due schedules, start-up pass", tick.Elapsed.TotalMilliseconds,
                $"{(await lib.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.FolderScan }, Ct)).Count} scan job(s) (deduplicated per folder)");
            foreach (var job in await lib.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.FolderScan, States = [JobState.Pending, JobState.Running] }, Ct))
            {
                await scheduler.CancelAsync(job.Id, Ct);
            }

            var heapBefore = Bench.ManagedHeapMiB();
            var coalesce = Stopwatch.StartNew();
            await store.SetWatchingEnabledAsync(true, Ct);
            await monitor.TickAsync(cancellationToken: Ct);
            watchers.Raise(WatcherSignal.Changed, 1_000_000);
            coalesce.Stop();
            Row("watcher: 1,000,000 change events counted (no event list)", coalesce.Elapsed.TotalMilliseconds,
                $"{watchers.Active} watcher(s); managed heap {heapBefore} → {Bench.ManagedHeapMiB()} MiB");
        }
        finally
        {
            await lib.Get<JobScheduler>().DisposeAsync();
            lib.Dispose();
        }
    }

    private const int SqliteConflictCap = Infrastructure.Catalog.SqliteAutomationStore.MaxConflictRows;
}
