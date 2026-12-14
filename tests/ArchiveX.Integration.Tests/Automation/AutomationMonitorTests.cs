using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Storage;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ArchiveX.Integration.Tests.Automation.AutomationKit;

namespace ArchiveX.Integration.Tests.Automation;

/// <summary>A watcher factory driven by the test: records registrations, raises signals, can refuse to watch.</summary>
internal sealed class ScriptedWatcherFactory : IDirectoryWatcherFactory
{
    private readonly List<Handle> _handles = [];

    public Exception? Refuse { get; set; }

    public int Registrations { get; private set; }

    public IReadOnlyList<string> Paths => _handles.Select(h => h.Path).ToList();

    public int Active => _handles.Count(h => !h.Disposed);

    public IDirectoryWatcher Watch(string path, Action<WatcherSignal> signal, Func<string, bool>? ignore = null)
    {
        Registrations++;
        if (Refuse is { } ex)
        {
            throw ex;
        }

        var handle = new Handle(path, signal);
        _handles.Add(handle);
        return handle;
    }

    public void Raise(WatcherSignal signal, int times = 1)
    {
        foreach (var handle in _handles.Where(h => !h.Disposed))
        {
            for (var i = 0; i < times; i++)
            {
                handle.Signal(signal);
            }
        }
    }

    private sealed class Handle(string path, Action<WatcherSignal> signal) : IDirectoryWatcher
    {
        public string Path { get; } = path;

        public Action<WatcherSignal> Signal { get; } = signal;

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }
}

/// <summary>
/// Criterion 4 and the scheduler: watcher events are hints that request a scan (coalesced, bounded), overflow / errors / lost
/// coverage always fall back to a scan, only verified available fixed folders are watched, a watcher never marks anything
/// missing, schedules run while ArchiveX runs, missed ones once at start, offline folders are skipped, paused scans stay paused.
/// </summary>
public class AutomationMonitorTests
{
    private static readonly AutomationMonitorOptions Options = new()
    {
        Quiet = TimeSpan.FromSeconds(5),
        MaxDelay = TimeSpan.FromSeconds(60),
        MinScanInterval = TimeSpan.FromSeconds(30),
        ReconcileInterval = TimeSpan.Zero,
        StartupDelay = TimeSpan.Zero,
        Zone = () => TimeZoneInfo.Utc,
    };

    private static async Task<(AutomationKit Kit, ScriptedWatcherFactory Watchers)> CreateKitAsync(bool start = true)
    {
        var watchers = new ScriptedWatcherFactory();
        var kit = await CreateAsync(null, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            s.Replace(ServiceDescriptor.Singleton<IDirectoryWatcherFactory>(watchers));
            s.Replace(ServiceDescriptor.Singleton(Options));
        }, start);
        return (kit, watchers);
    }

    private static async Task<Source> AvailableSourceAsync(AutomationKit kit, string name, params string[] files)
    {
        var folder = kit.Library.Directory.Combine(name);
        Directory.CreateDirectory(folder);
        foreach (var (file, i) in files.Select((f, i) => (f, i)))
        {
            HybridFixture.WriteFile(Path.Combine(folder, file), 20, i + 1);
        }

        var source = await kit.Library.Get<ISourceService>().RegisterAsync(folder, null, Ct);
        await kit.Library.Get<SourceStorageService>().CheckAsync(source.Id, queueScanOnReconnect: false, Ct);
        var checkedSource = (await kit.Library.Get<ISourceService>().GetAsync(source.Id, Ct))!;
        Assert.Equal(SourceState.Available, checkedSource.State);
        return checkedSource;
    }

    private static async Task<List<JobRecord>> ScansAsync(AutomationKit kit) =>
        [.. await kit.Library.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.FolderScan, Limit = 100 }, Ct)];

    private static async Task SettleScansAsync(AutomationKit kit)
    {
        foreach (var job in await ScansAsync(kit))
        {
            await kit.Scheduler.WaitAsync(job.Id);
        }
    }

    [Fact]
    public async Task Watching_is_off_until_enabled_and_then_covers_available_fixed_folders()
    {
        var (kit, watchers) = await CreateKitAsync();
        await using var _ = kit;
        var source = await AvailableSourceAsync(kit, "İzlenen", "a.txt");
        var monitor = kit.Library.Get<AutomationMonitor>();

        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(0, watchers.Registrations);
        Assert.Empty(await ScansAsync(kit));

        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        await monitor.TickAsync(cancellationToken: Ct);

        Assert.Equal([source.RootPath], watchers.Paths);
        Assert.Equal(1, monitor.WatcherCount);
        var scan = Assert.Single(await ScansAsync(kit)); // coverage before the watcher started is unknown: one reconciliation
        Assert.Equal(JobPriority.Normal, scan.Priority);
        await SettleScansAsync(kit);

        await kit.Store.SetWatchingEnabledAsync(false, Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(0, watchers.Active);
    }

    [Fact]
    public async Task A_burst_of_events_is_coalesced_into_one_scan_after_the_folder_is_quiet()
    {
        var (kit, watchers) = await CreateKitAsync();
        await using var _ = kit;
        await AvailableSourceAsync(kit, "Klasör", "a.txt");
        var monitor = kit.Library.Get<AutomationMonitor>();
        var clock = kit.Library.Clock;
        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        await SettleScansAsync(kit);
        clock.UtcNow += TimeSpan.FromMinutes(1);

        watchers.Raise(WatcherSignal.Changed, 10_000);
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Single(await ScansAsync(kit)); // not quiet yet: nothing new

        clock.UtcNow += TimeSpan.FromSeconds(6);
        await monitor.TickAsync(cancellationToken: Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(2, (await ScansAsync(kit)).Count); // exactly one scan for ten thousand events
        await SettleScansAsync(kit);

        // A folder that never goes quiet is scanned at the latest after the maximum delay.
        clock.UtcNow += TimeSpan.FromMinutes(1);
        for (var s = 0; s < 70; s += 2)
        {
            watchers.Raise(WatcherSignal.Changed);
            clock.UtcNow += TimeSpan.FromSeconds(2);
            await monitor.TickAsync(cancellationToken: Ct);
        }

        Assert.Equal(3, (await ScansAsync(kit)).Count);
    }

    [Fact]
    public async Task Overflow_and_watcher_errors_fall_back_to_a_scan_and_restart_the_watcher()
    {
        var (kit, watchers) = await CreateKitAsync();
        await using var _ = kit;
        await AvailableSourceAsync(kit, "Taşma", "a.txt");
        var monitor = kit.Library.Get<AutomationMonitor>();
        var clock = kit.Library.Clock;
        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        await SettleScansAsync(kit);
        clock.UtcNow += TimeSpan.FromMinutes(1);

        watchers.Raise(WatcherSignal.Overflow);
        await monitor.TickAsync(cancellationToken: Ct); // no quiet period: events were lost
        Assert.Equal(2, (await ScansAsync(kit)).Count);
        await SettleScansAsync(kit);
        clock.UtcNow += TimeSpan.FromMinutes(1);

        watchers.Raise(WatcherSignal.Error);
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(2, watchers.Registrations); // restarted
        Assert.Equal(1, watchers.Active);
        Assert.Equal(3, (await ScansAsync(kit)).Count);
    }

    [Fact]
    public async Task A_folder_that_cannot_be_watched_is_retried_with_back_off()
    {
        var (kit, watchers) = await CreateKitAsync();
        await using var _ = kit;
        await AvailableSourceAsync(kit, "Reddedilen", "a.txt");
        var monitor = kit.Library.Get<AutomationMonitor>();
        var clock = kit.Library.Clock;
        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        watchers.Refuse = new IOException("too many watchers");

        await monitor.TickAsync(cancellationToken: Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(1, watchers.Registrations); // not retried at once
        Assert.Equal("IOException", Assert.Single(monitor.GetWatchStatus()).Problem);
        Assert.Empty(await ScansAsync(kit));

        watchers.Refuse = null;
        clock.UtcNow += TimeSpan.FromMinutes(1.1);
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(2, watchers.Registrations);
        Assert.Equal(1, monitor.WatcherCount);
        Assert.Single(await ScansAsync(kit));
    }

    [Fact]
    public async Task An_unavailable_folder_is_not_watched_and_a_delete_hint_marks_nothing_missing()
    {
        var (kit, watchers) = await CreateKitAsync();
        await using var _ = kit;
        var source = await AvailableSourceAsync(kit, "Çıkarılan", "a.txt", "b.txt");
        var monitor = kit.Library.Get<AutomationMonitor>();
        var clock = kit.Library.Clock;
        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        await SettleScansAsync(kit);
        Assert.Equal(2, await kit.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        clock.UtcNow += TimeSpan.FromMinutes(1);

        // A hint that is wrong (the watcher says something changed, the files are all there): only the scan decides; nothing is missing.
        watchers.Raise(WatcherSignal.Changed, 3);
        clock.UtcNow += TimeSpan.FromSeconds(10);
        await monitor.TickAsync(cancellationToken: Ct);
        await SettleScansAsync(kit);
        Assert.Equal(2, (await ScansAsync(kit)).Count);
        Assert.All((await kit.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items, i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
        clock.UtcNow += TimeSpan.FromMinutes(1);

        // The folder disappears: Phase 15's storage check decides what that means; the watcher stops and its hints change nothing.
        Directory.Delete(source.RootPath, recursive: true);
        await kit.Library.Get<SourceStorageService>().CheckAsync(source.Id, queueScanOnReconnect: false, Ct);
        var afterCheck = (await kit.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Select(i => (i.Id, i.Availability)).ToList();
        watchers.Raise(WatcherSignal.Changed, 3);
        watchers.Raise(WatcherSignal.Overflow);
        clock.UtcNow += TimeSpan.FromSeconds(10);
        await monitor.TickAsync(cancellationToken: Ct);

        Assert.Equal(0, watchers.Active); // stopped under the old path
        Assert.Equal(2, (await ScansAsync(kit)).Count); // no scan from the hints
        Assert.Equal(afterCheck, (await kit.Library.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Select(i => (i.Id, i.Availability)).ToList());
    }

    [Theory]
    [InlineData(SourceState.Available, StorageClass.Fixed, true)]
    [InlineData(SourceState.Available, StorageClass.Virtual, true)]
    [InlineData(SourceState.Available, StorageClass.Removable, false)]
    [InlineData(SourceState.Available, StorageClass.Network, false)]
    [InlineData(SourceState.Offline, StorageClass.Fixed, false)]
    [InlineData(SourceState.Unreachable, StorageClass.Fixed, false)]
    [InlineData(SourceState.AccessDenied, StorageClass.Fixed, false)]
    [InlineData(SourceState.FolderMissing, StorageClass.Fixed, false)]
    [InlineData(SourceState.IdentityMismatch, StorageClass.Fixed, false)]
    [InlineData(SourceState.Removed, StorageClass.Fixed, false)]
    [InlineData(SourceState.Unknown, StorageClass.Fixed, false)]
    public void Only_verified_available_fixed_folders_are_watchable(SourceState state, StorageClass storageClass, bool watchable)
    {
        var source = new Source
        {
            Id = Guid.NewGuid(),
            RootPath = @"C:\x",
            DisplayName = "x",
            AddedUtc = DateTimeOffset.UnixEpoch,
            State = state,
            StorageClass = storageClass,
            Identity = new StorageIdentity { VolumeSerial = 1, RootFileId = new string('a', 32) },
        };

        Assert.Equal(watchable, AutomationMonitor.IsWatchable(source));
        Assert.False(AutomationMonitor.IsWatchable(source with { Identity = StorageIdentity.None })); // never by path alone
        Assert.False(AutomationMonitor.IsWatchable(source with { RelocatingFrom = @"D:\x" })); // drive-letter change in progress
        Assert.False(AutomationMonitor.IsWatchable(source with { IsEnabled = false }));
    }

    [Fact]
    public async Task A_paused_scan_is_never_resumed_by_a_hint_or_a_schedule()
    {
        var (kit, watchers) = await CreateKitAsync(start: false);
        await using var _ = kit;
        var source = await AvailableSourceAsync(kit, "Duraklatılmış", "a.txt");
        var paused = await kit.Scheduler.EnqueueAsync(JobRequests.Scan(source.Id, source.DisplayName), Ct);
        Assert.True(await kit.Scheduler.PauseAsync(paused.Job.Id, Ct));
        var monitor = kit.Library.Get<AutomationMonitor>();
        var clock = kit.Library.Clock;
        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        await kit.Store.SaveScheduleAsync(new ScanSchedule
        {
            Id = Guid.NewGuid(), Kind = ScanScheduleKind.Interval, IntervalMinutes = 15, IsEnabled = true,
            CreatedUtc = clock.UtcNow.AddHours(-1), ModifiedUtc = clock.UtcNow.AddHours(-1),
        }, Ct);

        await monitor.TickAsync(startup: true, Ct);
        watchers.Raise(WatcherSignal.Overflow);
        clock.UtcNow += TimeSpan.FromMinutes(5);
        await monitor.TickAsync(cancellationToken: Ct);

        var scan = Assert.Single(await ScansAsync(kit));
        Assert.Equal(JobState.Paused, scan.State);
        Assert.Equal("queued:0;offline:0;paused:1;missing:0", Assert.Single(await kit.Store.ListSchedulesAsync(Ct)).LastResult);
    }

    [Fact]
    public async Task Schedules_run_missed_occurrences_once_skip_offline_folders_and_run_startup_schedules_once()
    {
        var (kit, _) = await CreateKitAsync(start: false); // jobs stay queued during the start-up pass: both schedules must find the same pending scan (CI finding)
        await using var __ = kit;
        var available = await AvailableSourceAsync(kit, "Var", "a.txt");
        var gone = await AvailableSourceAsync(kit, "Yok", "b.txt");
        Directory.Delete(gone.RootPath, recursive: true);
        await kit.Library.Get<SourceStorageService>().CheckAsync(gone.Id, queueScanOnReconnect: false, Ct);
        await JobTestKit.WaitUntilAsync(async () =>
        {
            await kit.Library.Get<SourceStorageService>().CheckAsync(gone.Id, queueScanOnReconnect: false, Ct);
            return (await kit.Library.Get<ISourceService>().GetAsync(gone.Id, Ct))!.State is not (SourceState.Available or SourceState.Unknown);
        });
        var clock = kit.Library.Clock;
        var monitor = kit.Library.Get<AutomationMonitor>();
        var daily = new ScanSchedule
        {
            Id = Guid.NewGuid(), Kind = ScanScheduleKind.Daily, TimeOfDayMinutes = 3 * 60, IsEnabled = true,
            CreatedUtc = clock.UtcNow.AddDays(-10), ModifiedUtc = clock.UtcNow.AddDays(-10), LastRunUtc = clock.UtcNow.AddDays(-9), // ArchiveX was closed for days
        };
        var startup = new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.AtStartup, SourceId = available.Id, IsEnabled = true, CreatedUtc = clock.UtcNow, ModifiedUtc = clock.UtcNow };
        var disabled = daily with { Id = Guid.NewGuid(), IsEnabled = false };
        await kit.Store.SaveScheduleAsync(daily, Ct);
        await kit.Store.SaveScheduleAsync(startup, Ct);
        await kit.Store.SaveScheduleAsync(disabled, Ct);

        await monitor.TickAsync(cancellationToken: Ct); // before the start-up pass: schedules wait
        Assert.Empty(await ScansAsync(kit));
        await monitor.TickAsync(startup: true, Ct);

        var schedules = (await kit.Store.ListSchedulesAsync(Ct)).ToDictionary(s => s.Id);
        Assert.Equal("queued:1;offline:1;paused:0;missing:0", schedules[daily.Id].LastResult); // nine missed days: one run
        Assert.Equal(clock.UtcNow, schedules[daily.Id].LastRunUtc);
        Assert.StartsWith("queued:1", schedules[startup.Id].LastResult, StringComparison.Ordinal);
        Assert.Equal(disabled.LastRunUtc, schedules[disabled.Id].LastRunUtc); // untouched
        Assert.Single(await ScansAsync(kit)); // both schedules asked for the same folder: one scan (deduplicated)
        await kit.Scheduler.StartAsync(Ct);
        await SettleScansAsync(kit);

        clock.UtcNow += TimeSpan.FromHours(1);
        await monitor.TickAsync(cancellationToken: Ct);
        await monitor.TickAsync(startup: true, Ct); // the start-up pass runs once per session
        Assert.Single(await ScansAsync(kit));

        clock.UtcNow = ScheduleCalculator.NextDue((await kit.Store.ListSchedulesAsync(Ct)).Single(s => s.Id == daily.Id), clock.UtcNow, TimeZoneInfo.Utc)!.Value;
        await monitor.TickAsync(cancellationToken: Ct);
        Assert.Equal(2, (await ScansAsync(kit)).Count);
        Assert.True((await kit.Library.Get<IJobStore>().ListAsync(new JobListQuery { Kind = JobKind.FolderScan }, Ct)).All(j => j.DedupKey == JobDedupKeys.Scan(available.Id)));
    }

    /// <summary>The real FileSystemWatcher: changes are reported; a flooded buffer is reported as overflow (and then means a scan).</summary>
    [Fact]
    public async Task The_real_watcher_reports_changes_and_overflow()
    {
        using var dir = new TestDirectory();
        var folder = dir.Combine("gerçek");
        Directory.CreateDirectory(folder);
        var factory = new FileSystemDirectoryWatcherFactory(4096);
        var signals = new System.Collections.Concurrent.ConcurrentQueue<WatcherSignal>();
        var block = new ManualResetEventSlim(false);
        var first = true;
        using (factory.Watch(folder, s =>
        {
            signals.Enqueue(s);
            if (first)
            {
                first = false;
                block.Wait(TimeSpan.FromSeconds(10)); // the handler is busy: the kernel buffer fills up
            }
        }))
        {
            File.WriteAllText(Path.Combine(folder, "ilk.txt"), "x");
            for (var i = 0; i < 3_000; i++)
            {
                File.WriteAllText(Path.Combine(folder, $"dosya-uzun-bir-ad-{i:D5}.txt"), "x");
            }

            block.Set();
            await JobTestKit.WaitUntilAsync(() => Task.FromResult(signals.Contains(WatcherSignal.Overflow)), TimeSpan.FromSeconds(20));
        }

        Assert.Contains(WatcherSignal.Changed, signals);
        Assert.Contains(WatcherSignal.Overflow, signals);
        Assert.Throws<DirectoryNotFoundException>(() => factory.Watch(dir.Combine("yok"), _ => { }));
    }

    [Fact]
    public async Task The_real_watcher_drives_a_scan_that_finds_a_changed_file()
    {
        var kit = await CreateAsync(null, s =>
        {
            ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(s);
            s.Replace(ServiceDescriptor.Singleton(Options));
        });
        await using var _ = kit;
        var source = await AvailableSourceAsync(kit, "Canlı", "a.txt");
        var monitor = kit.Library.Get<AutomationMonitor>();
        var clock = kit.Library.Clock;
        await kit.Store.SetWatchingEnabledAsync(true, Ct);
        await monitor.TickAsync(cancellationToken: Ct);
        await SettleScansAsync(kit);
        Assert.Equal(1, await kit.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        clock.UtcNow += TimeSpan.FromMinutes(1);

        HybridFixture.WriteFile(Path.Combine(source.RootPath, "yeni.txt"), 30, 9);
        await JobTestKit.WaitUntilAsync(async () =>
        {
            clock.UtcNow += TimeSpan.FromSeconds(6);
            await monitor.TickAsync(cancellationToken: Ct);
            return (await ScansAsync(kit)).Count >= 2;
        }, TimeSpan.FromSeconds(20));
        await SettleScansAsync(kit);

        Assert.Equal(2, await kit.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        await monitor.StopAsync();
        monitor.Dispose();
    }
}
