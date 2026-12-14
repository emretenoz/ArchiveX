using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Automation;

/// <summary>What a directory watcher reports. None of these says what happened to a file: they are hints that a folder needs a scan.</summary>
public enum WatcherSignal
{
    /// <summary>Something below the folder was created, changed, deleted or renamed.</summary>
    Changed = 0,

    /// <summary>The watcher's buffer overflowed: events were lost, the folder must be scanned.</summary>
    Overflow = 1,

    /// <summary>The watcher stopped working (folder gone, network error ...): it is restarted and the folder is scanned.</summary>
    Error = 2,
}

/// <summary>An active directory watcher (disposing it stops it and releases its directory handle).</summary>
public interface IDirectoryWatcher : IDisposable;

/// <summary>Creates directory watchers (FileSystemWatcher in Infrastructure; scripted in tests).</summary>
public interface IDirectoryWatcherFactory
{
    /// <summary>Starts watching <paramref name="path"/> and its subfolders. Signals arrive on any thread.</summary>
    /// <exception cref="IOException">The folder cannot be watched (gone, not supported, too many watchers).</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the folder was denied.</exception>
    /// <exception cref="ArgumentException">The path is not a watchable folder.</exception>
    /// <param name="ignore">ADR-165: true for a changed path below an excluded folder, which is not a reason to scan.</param>
    IDirectoryWatcher Watch(string path, Action<WatcherSignal> signal, Func<string, bool>? ignore = null);
}

/// <summary>Limits and timings of <see cref="AutomationMonitor"/> (defaults documented in docs/AUTOMATION_ENGINE.md).</summary>
public sealed class AutomationMonitorOptions
{
    public TimeSpan Tick { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Delay after start before missed and start-up schedules run (start-up work first).</summary>
    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>A folder is scanned when it has been quiet this long after its last change ...</summary>
    public TimeSpan Quiet { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>... or at the latest this long after its first unhandled change (busy folders).</summary>
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>At most one watcher-requested scan per folder per interval.</summary>
    public TimeSpan MinScanInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the set of watched folders is compared with the registered sources and their states.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(15);

    public int MaxWatchers { get; set; } = 64;

    /// <summary>Failed registrations are retried after 1 min, doubling up to this.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The current time zone (re-read so a time-zone change is noticed without a restart).</summary>
    public Func<TimeZoneInfo> Zone { get; set; } = () =>
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local;
    };
}

/// <summary>Watched-folder state shown in the UI.</summary>
public sealed record WatchStatus(Guid SourceId, string Name, bool IsWatching, string? Problem, DateTimeOffset? LastScanQueuedUtc);

/// <summary>
/// Folder watching and scheduled scans while ArchiveX runs (Phase 14, ADR-116, ADR-118). Both only ask the job engine for ordinary
/// <see cref="JobKind.FolderScan"/> jobs, which do the identity checks of Phase 15 and decide every catalog change:
/// <list type="bullet">
/// <item>A watcher event is a hint: it is counted per folder (no event list, so nothing can grow without bound) and, after the
/// folder is quiet (or a maximum delay), one scan is requested. Overflow, a watcher error, or a (re)started watcher means events
/// may have been missed: a scan is requested. A watcher never marks anything missing.</item>
/// <item>Only folders that are enabled, not removed, Available with a recorded identity, and on fixed (or subst) storage are
/// watched: an offline, unreachable, mismatched or re-lettered folder is not watched under its old path, and removable drives are
/// not held open (a watcher's handle would block safe removal). Network shares are left to scheduled scans.</item>
/// <item>Schedules are evaluated from their persisted last run with <see cref="ScheduleCalculator"/>; missed occurrences run once
/// at the next start; offline folders are skipped (their reconnection already queues a scan); a folder whose scan the user paused
/// is never resumed by a schedule or a watcher.</item>
/// </list>
/// </summary>
public sealed class AutomationMonitor : IDisposable
{
    private readonly IAutomationStore _store;
    private readonly ISourceService _sources;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly IDirectoryWatcherFactory _watchers;
    private readonly IClock _clock;
    private readonly AutomationMonitorOptions _options;
    private readonly ILogger<AutomationMonitor> _logger;
    private readonly Dictionary<Guid, Watch> _watches = [];
    private readonly ExclusionPlanFactory _plans;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _tickLock = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private DateTimeOffset _lastReconcile = DateTimeOffset.MinValue;
    private bool _startupDone;

    public AutomationMonitor(IAutomationStore store, ISourceService sources, IJobScheduler scheduler, IJobStore jobs, IDirectoryWatcherFactory watchers,
        IClock clock, AutomationMonitorOptions options, ILogger<AutomationMonitor> logger, ExclusionPlanFactory plans)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _watchers = watchers ?? throw new ArgumentNullException(nameof(watchers));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _plans = plans ?? throw new ArgumentNullException(nameof(plans));
    }

    private sealed class Watch
    {
        public required Guid SourceId { get; init; }

        public required string Name { get; set; }

        public string? Root { get; set; }

        public IDirectoryWatcher? Watcher { get; set; }

        /// <summary>What the folder leaves out, refreshed on every reconcile (a change applies without restarting the watcher).</summary>
        public volatile ExclusionPlan? Plan;

        public long Events { get; set; }

        public DateTimeOffset? FirstEvent { get; set; }

        public DateTimeOffset? LastEvent { get; set; }

        /// <summary>Events may have been missed (overflow, error, watcher (re)started): scan regardless of quiet time.</summary>
        public bool Uncertain { get; set; }

        public bool Restart { get; set; }

        public DateTimeOffset? LastScanQueued { get; set; }

        public int Failures { get; set; }

        public DateTimeOffset RetryAfter { get; set; }

        public string? Problem { get; set; }

        public int Generation { get; set; }
    }

    /// <summary>Raised (on a background thread) when a scan was requested because of a watcher or a schedule.</summary>
    public event EventHandler<Guid>? ScanRequested;

    public int WatcherCount
    {
        get
        {
            lock (_gate)
            {
                return _watches.Values.Count(w => w.Watcher is not null);
            }
        }
    }

    public IReadOnlyList<WatchStatus> GetWatchStatus()
    {
        lock (_gate)
        {
            return _watches.Values.Select(w => new WatchStatus(w.SourceId, w.Name, w.Watcher is not null, w.Problem, w.LastScanQueued)).ToList();
        }
    }

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        var started = _clock.UtcNow;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(_options.Tick);
            do
            {
                try
                {
                    var startup = !_startupDone && _clock.UtcNow - started >= _options.StartupDelay;
                    await TickAsync(startup, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Automation monitoring tick failed; it runs again shortly");
                }
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }, token);
    }

    public async Task StopAsync()
    {
        if (_stop is null || _loop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        _loop = null;
        StopWatchers();
    }

    public void Dispose()
    {
        _stop?.Cancel();
        StopWatchers();
        _stop?.Dispose();
        _tickLock.Dispose();
    }

    private void StopWatchers()
    {
        lock (_gate)
        {
            foreach (var watch in _watches.Values)
            {
                watch.Watcher?.Dispose();
                watch.Watcher = null;
            }

            _watches.Clear();
        }
    }

    /// <summary>
    /// One monitoring step (the loop calls it every <see cref="AutomationMonitorOptions.Tick"/>; tests call it directly).
    /// <paramref name="startup"/> runs the start-up pass once: missed schedules and "at start-up" schedules.
    /// </summary>
    public async Task TickAsync(bool startup = false, CancellationToken cancellationToken = default)
    {
        await _tickLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _clock.UtcNow;
            var sources = await _sources.ListSourcesAsync(cancellationToken).ConfigureAwait(false);
            if (startup && !_startupDone)
            {
                _startupDone = true;
                await RunSchedulesAsync(now, sources, startup: true, cancellationToken).ConfigureAwait(false);
            }
            else if (_startupDone)
            {
                await RunSchedulesAsync(now, sources, startup: false, cancellationToken).ConfigureAwait(false);
            }

            if (now - _lastReconcile >= _options.ReconcileInterval || HasRestarts())
            {
                _lastReconcile = now;
                await ReconcileWatchersAsync(now, sources, cancellationToken).ConfigureAwait(false);
            }

            await FlushAsync(now, sources, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _tickLock.Release();
        }
    }

    // ------------------------------------------------------------------ schedules

    private async Task RunSchedulesAsync(DateTimeOffset now, IReadOnlyList<Source> sources, bool startup, CancellationToken cancellationToken)
    {
        var zone = _options.Zone();
        foreach (var schedule in await _store.ListSchedulesAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!schedule.IsEnabled)
            {
                continue;
            }

            var due = schedule.Kind == ScanScheduleKind.AtStartup ? startup : ScheduleCalculator.IsDue(schedule, now, zone);
            if (!due)
            {
                continue;
            }

            var result = await DispatchAsync(schedule.SourceId, sources, cancellationToken).ConfigureAwait(false);
            await _store.MarkScheduleRunAsync(schedule.Id, now, result, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Scheduled scan {Schedule} ({Kind}) dispatched: {Result}", schedule.Id, schedule.Kind, result);
        }
    }

    /// <summary>Requests scans of one folder or every folder: offline ones are skipped, paused scans are left paused.</summary>
    private async Task<string> DispatchAsync(Guid? sourceId, IReadOnlyList<Source> sources, CancellationToken cancellationToken)
    {
        int queued = 0, offline = 0, paused = 0, missing = 0;
        var targets = sourceId is { } id ? sources.Where(s => s.Id == id).ToList() : sources.Where(s => s.IsEnabled && !s.IsRemoved).ToList();
        if (sourceId is not null && targets.Count == 0)
        {
            missing++;
        }

        foreach (var source in targets)
        {
            if (!source.IsEnabled || source.IsRemoved)
            {
                missing++;
                continue;
            }

            if (!IsReachable(source.State))
            {
                offline++;
                continue;
            }

            switch (await RequestScanAsync(source, cancellationToken).ConfigureAwait(false))
            {
                // A scan that is already queued or running covers the occurrence (one scan per folder, never a second in parallel).
                case ScanRequest.Queued or ScanRequest.AlreadyQueued or ScanRequest.Busy:
                    queued++;
                    break;
                case ScanRequest.Paused:
                    paused++;
                    break;
            }
        }

        return string.Create(CultureInfo.InvariantCulture, $"queued:{queued};offline:{offline};paused:{paused};missing:{missing}");
    }

    /// <summary>States in which a scan may be requested: the scanner itself re-checks identity before walking.</summary>
    private static bool IsReachable(SourceState state) => state is SourceState.Available or SourceState.Unknown;

    private enum ScanRequest
    {
        Queued,
        AlreadyQueued,

        /// <summary>A scan of the folder is running now: changes made during it may be missed, so ask again later.</summary>
        Busy,

        /// <summary>The user paused this folder's scan: it is never resumed automatically.</summary>
        Paused,
    }

    private async Task<ScanRequest> RequestScanAsync(Source source, CancellationToken cancellationToken)
    {
        var active = await _jobs.ListAsync(new JobListQuery
        {
            Kind = JobKind.FolderScan,
            States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted],
            Limit = 200,
        }, cancellationToken).ConfigureAwait(false);
        var existing = active.FirstOrDefault(j => j.DedupKey == JobDedupKeys.Scan(source.Id));
        switch (existing?.State)
        {
            case JobState.Paused or JobState.Interrupted:
                return ScanRequest.Paused;
            case JobState.Running:
                return ScanRequest.Busy;
            case JobState.Pending:
                return ScanRequest.AlreadyQueued;
        }

        // Normal priority: never resumes a paused scan (only a user request does) and yields to user work.
        var result = await _scheduler.EnqueueAsync(JobRequests.Scan(source.Id, source.DisplayName, JobPriority.Normal), cancellationToken).ConfigureAwait(false);
        ScanRequested?.Invoke(this, source.Id);
        return result.Created ? ScanRequest.Queued : result.Job.State == JobState.Running ? ScanRequest.Busy : ScanRequest.AlreadyQueued;
    }

    // ------------------------------------------------------------------ watchers

    /// <summary>Whether a folder may be watched now (state, identity, storage class).</summary>
    public static bool IsWatchable(Source source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.IsEnabled && !source.IsRemoved && source.State == SourceState.Available && source.Identity != StorageIdentity.None
            && source.RelocatingFrom is null && source.StorageClass is StorageClass.Fixed or StorageClass.Virtual;
    }

    private bool HasRestarts()
    {
        lock (_gate)
        {
            return _watches.Values.Any(w => w.Restart);
        }
    }

    private async Task ReconcileWatchersAsync(DateTimeOffset now, IReadOnlyList<Source> sources, CancellationToken cancellationToken)
    {
        var enabled = await _store.IsWatchingEnabledAsync(cancellationToken).ConfigureAwait(false);
        var wanted = enabled
            ? sources.Where(IsWatchable).OrderBy(s => s.Id.ToString("D"), StringComparer.Ordinal).Take(_options.MaxWatchers).ToDictionary(s => s.Id)
            : [];
        var tooMany = enabled ? sources.Count(IsWatchable) - wanted.Count : 0;
        List<(Watch Watch, Source Source)> toStart = [];
        lock (_gate)
        {
            foreach (var watch in _watches.Values.ToList())
            {
                if (!wanted.TryGetValue(watch.SourceId, out var source) || !string.Equals(source.RootPath, watch.Root, StringComparison.OrdinalIgnoreCase) || watch.Restart)
                {
                    // Gone, offline, re-lettered, identity changed, or failing: stop watching under the old path.
                    watch.Watcher?.Dispose();
                    watch.Watcher = null;
                    if (source is null)
                    {
                        _watches.Remove(watch.SourceId);
                    }
                }
            }

            foreach (var source in wanted.Values)
            {
                if (!_watches.TryGetValue(source.Id, out var watch))
                {
                    watch = new Watch { SourceId = source.Id, Name = source.DisplayName };
                    _watches[source.Id] = watch;
                }

                watch.Name = source.DisplayName;
                if (watch.Watcher is null && now >= watch.RetryAfter)
                {
                    toStart.Add((watch, source));
                }
            }
        }

        List<(Watch Watch, Source Source)> watched;
        lock (_gate)
        {
            watched = [.. wanted.Values.Where(s => _watches.ContainsKey(s.Id)).Select(s => (_watches[s.Id], s))];
        }

        foreach (var (watch, source) in watched)
        {
            var settings = await _sources.GetExclusionSettingsAsync(source.Id, cancellationToken).ConfigureAwait(false);
            watch.Plan = await _plans.CreateAsync(source.RootPath, settings, cancellationToken).ConfigureAwait(false);
        }

        foreach (var (watch, source) in toStart)
        {
            Start(watch, source, now);
        }

        if (tooMany > 0)
        {
            _logger.LogWarning("{Count} folder(s) are not watched: at most {Max} folders are watched at once (scheduled scans still cover them)", tooMany, _options.MaxWatchers);
        }
    }

    private void Start(Watch watch, Source source, DateTimeOffset now)
    {
        int generation;
        lock (_gate)
        {
            generation = ++watch.Generation;
        }

        IDirectoryWatcher? watcher = null;
        string? problem = null;
        try
        {
            watcher = _watchers.Watch(source.RootPath, signal => OnSignal(watch, generation, signal), path => watch.Plan?.Ignores(path) == true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            problem = ex.GetType().Name;
            _logger.LogWarning("Folder {Source} cannot be watched ({Error}); scheduled scans still cover it", source.Id, ex.GetType().Name);
        }

        lock (_gate)
        {
            watch.Root = source.RootPath;
            watch.Restart = false;
            if (watcher is null)
            {
                watch.Failures++;
                watch.Problem = problem;
                var delay = TimeSpan.FromMinutes(Math.Min(Math.Pow(2, watch.Failures - 1), _options.MaxRetryDelay.TotalMinutes));
                watch.RetryAfter = now + delay;
                return;
            }

            watch.Watcher = watcher;
            watch.Failures = 0;
            watch.Problem = null;

            // Changes made while the folder was not watched (closed, offline, failed watcher) are unknown: reconcile once.
            watch.Uncertain = true;
            watch.FirstEvent ??= now;
            watch.LastEvent = now;
        }
    }

    private void OnSignal(Watch watch, int generation, WatcherSignal signal)
    {
        var now = _clock.UtcNow;
        lock (_gate)
        {
            if (watch.Generation != generation)
            {
                return; // a late event from a watcher that was replaced
            }

            watch.Events++;
            watch.FirstEvent ??= now;
            watch.LastEvent = now;
            if (signal != WatcherSignal.Changed)
            {
                watch.Uncertain = true;
            }

            if (signal == WatcherSignal.Error)
            {
                watch.Restart = true;
                watch.Problem = "watcher-error";
            }
        }
    }

    private async Task FlushAsync(DateTimeOffset now, IReadOnlyList<Source> sources, CancellationToken cancellationToken)
    {
        List<Watch> due = [];
        lock (_gate)
        {
            foreach (var watch in _watches.Values)
            {
                if (watch.FirstEvent is not { } first || watch.LastEvent is not { } last)
                {
                    continue;
                }

                if (watch.LastScanQueued is { } previous && now - previous < _options.MinScanInterval && now >= previous)
                {
                    continue;
                }

                if (watch.Uncertain || now - last >= _options.Quiet || now - first >= _options.MaxDelay)
                {
                    due.Add(watch);
                }
            }
        }

        foreach (var watch in due)
        {
            var source = sources.FirstOrDefault(s => s.Id == watch.SourceId);
            if (source is null || !IsReachable(source.State))
            {
                continue; // offline meanwhile: never scan (or mark anything) on a hint; reconnection queues its own scan
            }

            var request = await RequestScanAsync(source, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (request is ScanRequest.Queued or ScanRequest.AlreadyQueued)
                {
                    // A pending scan has not started yet, so it sees every change counted so far.
                    watch.Events = 0;
                    watch.FirstEvent = null;
                    watch.LastEvent = null;
                    watch.Uncertain = false;
                    watch.LastScanQueued = now;
                }

                // Busy or paused: keep the hint and ask again on a later tick.
            }
        }
    }
}
