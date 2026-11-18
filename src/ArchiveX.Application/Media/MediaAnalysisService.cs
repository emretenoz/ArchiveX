using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Application.Media;

/// <summary>What a media-analysis job does. Values are persisted in payloads.</summary>
public enum MediaAnalysisMode
{
    /// <summary>Analyse new and changed files, then update the groups.</summary>
    Analyze = 0,

    /// <summary>Remove every stored analysis record (files and user data are not touched).</summary>
    Clear = 1,

    /// <summary>Analyse every file again, even when its bytes were analysed before (after a codec was installed, for example).</summary>
    Reanalyze = 2,
}

public sealed record MediaAnalysisPayload(MediaAnalysisMode Mode);

public sealed record MediaAnalysisStatus(bool Enabled, bool StoresLocations, MediaCounts Counts, JobRecord? ActiveJob);

/// <summary>
/// The user's choices about media analysis (Phase 13, ADR-094): analysis on by default (local technical facts, embedded tags and
/// picture fingerprints in this catalog only), storing GPS coordinates off by default. Turning analysis off stops a running job and
/// keeps what is stored until it is cleared; clearing removes the records and never touches files, descriptions or tags.
/// </summary>
public sealed class MediaAnalysisService
{
    public const string DedupKey = "media:analysis";

    private readonly IMediaCatalog _catalog;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;

    public MediaAnalysisService(IMediaCatalog catalog, IJobScheduler scheduler, IJobStore jobs)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
    }

    public static JobRequest Request(MediaAnalysisMode mode, JobPriority priority) =>
        new(JobKind.MediaAnalysis, priority)
        {
            PayloadJson = JobJson.Serialize(new MediaAnalysisPayload(mode)),
            DedupKey = DedupKey,
            Subject = mode.ToString().ToLowerInvariant(),
        };

    public async Task<MediaAnalysisStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var enabled = await _catalog.IsEnabledAsync(cancellationToken).ConfigureAwait(false);
        var locations = await _catalog.StoresLocationsAsync(cancellationToken).ConfigureAwait(false);
        var counts = await _catalog.CountAsync(cancellationToken).ConfigureAwait(false);
        return new MediaAnalysisStatus(enabled, locations, counts, await ActiveJobAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Turns analysis on (and queues it) or off (and cancels a running or queued analysis).</summary>
    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _catalog.SetEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
        if (enabled)
        {
            await _scheduler.EnqueueAsync(Request(MediaAnalysisMode.Analyze, JobPriority.User), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await ActiveJobAsync(cancellationToken).ConfigureAwait(false) is { } job && ModeOf(job) != MediaAnalysisMode.Clear)
        {
            await _scheduler.CancelAsync(job.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Storing coordinates on or off. Off removes every stored coordinate now (the "has a location" flag stays).</summary>
    public Task SetStoresLocationsAsync(bool store, CancellationToken cancellationToken = default) =>
        _catalog.SetStoresLocationsAsync(store, cancellationToken);

    /// <summary>Queues an incremental analysis when analysis is on (after scans and imports, and at start-up).</summary>
    public async Task<bool> QueueIfEnabledAsync(CancellationToken cancellationToken = default)
    {
        if (!await _catalog.IsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return (await _scheduler.EnqueueAsync(Request(MediaAnalysisMode.Analyze, JobPriority.Maintenance), cancellationToken).ConfigureAwait(false)).Created;
    }

    /// <summary>User request: analyse new and changed files now, or every file again.</summary>
    public async Task<JobEnqueueResult> AnalyzeNowAsync(bool everything, CancellationToken cancellationToken = default)
    {
        if (!await _catalog.IsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Media analysis is turned off.");
        }

        return await _scheduler.EnqueueAsync(Request(everything ? MediaAnalysisMode.Reanalyze : MediaAnalysisMode.Analyze, JobPriority.User), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Removes every stored analysis record (a job: progress, cancellable). Analysis is turned off first so nothing is analysed
    /// again; a running analysis is cancelled. Older database backups still contain the records they had.
    /// </summary>
    public async Task<JobEnqueueResult> ClearAsync(CancellationToken cancellationToken = default)
    {
        await _catalog.SetEnabledAsync(false, cancellationToken).ConfigureAwait(false);
        if (await ActiveJobAsync(cancellationToken).ConfigureAwait(false) is { } job && ModeOf(job) != MediaAnalysisMode.Clear)
        {
            await _scheduler.CancelAsync(job.Id, cancellationToken).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromSeconds(30));
            await _scheduler.WaitForSettledAsync(job.Id, wait.Token).ConfigureAwait(false);
        }

        return await _scheduler.EnqueueAsync(Request(MediaAnalysisMode.Clear, JobPriority.User), cancellationToken).ConfigureAwait(false);
    }

    private async Task<JobRecord?> ActiveJobAsync(CancellationToken cancellationToken)
    {
        var jobs = await _jobs.ListAsync(new JobListQuery
        {
            Kind = JobKind.MediaAnalysis,
            States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted],
            Limit = 5,
        }, cancellationToken).ConfigureAwait(false);
        return jobs.Count == 0 ? null : jobs[0];
    }

    public static MediaAnalysisMode ModeOf(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return string.IsNullOrWhiteSpace(job.PayloadJson) ? MediaAnalysisMode.Analyze : JobJson.Deserialize<MediaAnalysisPayload>(job.PayloadJson, "payload").Mode;
    }
}

/// <summary>
/// Keeps media analysis current while it is on: after a folder scan or an import completes, an incremental analysis is queued
/// (deduplicated, maintenance priority). Subscribes to scheduler events; never blocks them.
/// </summary>
public sealed class MediaAnalysisCoordinator : IDisposable
{
    private readonly IJobScheduler _scheduler;
    private readonly MediaAnalysisService _service;
    private bool _started;

    public MediaAnalysisCoordinator(IJobScheduler scheduler, MediaAnalysisService service)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    /// <summary>Raised when queuing failed (logged by the host; the next scan or start-up tries again).</summary>
    public event EventHandler<Exception>? QueueFailed;

    public void Start()
    {
        if (!_started)
        {
            _started = true;
            _scheduler.JobChanged += OnJobChanged;
        }
    }

    public void Dispose()
    {
        if (_started)
        {
            _scheduler.JobChanged -= OnJobChanged;
            _started = false;
        }
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (e.LiveProgress is null && e.Job.State == JobState.Completed && e.Job.Kind is JobKind.FolderScan or JobKind.ManagedImport)
        {
            _ = QueueAsync();
        }
    }

    private async Task QueueAsync()
    {
        try
        {
            await _service.QueueIfEnabledAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or OperationCanceledException)
        {
            QueueFailed?.Invoke(this, ex);
        }
    }
}
