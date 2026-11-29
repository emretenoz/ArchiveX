using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Domain.Jobs;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Jobs;

public sealed class JobSchedulerOptions
{
    /// <summary>Concurrent disk-heavy jobs. One keeps HDDs sequential; SSD users lose little.</summary>
    public int DiskSlots { get; set; } = 1;

    /// <summary>Concurrent CPU/database jobs.</summary>
    public int CpuSlots { get; set; } = Math.Clamp(Environment.ProcessorCount / 4, 1, 2);

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Minimum time between durable checkpoints written by handlers.</summary>
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The queue is re-read at least this often even without a signal.</summary>
    public TimeSpan IdlePollInterval { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan ProgressEventInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>A running pausable maintenance job steps aside (and is re-queued) when a user job needs its slot.</summary>
    public bool YieldMaintenanceToUserJobs { get; set; } = true;

    public TimeSpan CompletedRetention { get; set; } = TimeSpan.FromDays(90);
}

/// <summary>
/// In-process scheduler for persistent jobs. SQLite (<see cref="IJobStore"/>) is the source of truth; this class only
/// decides what runs now. Bounded: one dispatcher loop plus at most <c>DiskSlots + CpuSlots</c> concurrently executing
/// handlers. Jobs that share a lock key never overlap. Every state change is conditional, so a cancel that races with
/// completion produces exactly one final state.
/// </summary>
public sealed class JobScheduler : IJobScheduler, IAsyncDisposable, IDisposable
{
    private readonly IJobStore _store;
    private readonly Dictionary<JobKind, IJobHandler> _handlers;
    private readonly IClock _clock;
    private readonly IActivityLog _activity;
    private readonly ILogger<JobScheduler> _logger;
    private readonly JobSchedulerOptions _options;
    private readonly ConcurrentDictionary<Guid, RunningJob> _running = new();

    // Jobs that have left _running but whose final JobChanged event is not raised yet (the job's record is read in between): a
    // WaitForSettledAsync that starts in that gap must wait for the event, or an observer sees it after the waiter has returned.
    private readonly ConcurrentDictionary<Guid, byte> _publishingFinal = new();
    private readonly Lock _sync = new();
    private readonly HashSet<string> _heldLocks = new(StringComparer.Ordinal);
    private readonly int[] _usedSlots = new int[2];
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private int _disposed;

    public JobScheduler(IJobStore store, IEnumerable<IJobHandler> handlers, IClock clock, IActivityLog activity, ILogger<JobScheduler> logger, JobSchedulerOptions options)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(handlers);
        // Like any DI registration, the last handler registered for a kind wins (lets tests and hosts override one).
        _handlers = handlers.GroupBy(h => h.Kind).ToDictionary(g => g.Key, g => g.Last());
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.DiskSlots, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.CpuSlots, 1);
    }

    public event EventHandler<JobChangedEventArgs>? JobChanged;

    public bool IsRunning => _loop is { IsCompleted: false };

    /// <summary>Number of handlers executing right now (tests and diagnostics).</summary>
    public int ExecutingCount => _running.Count;

    public JobTraits? GetTraits(JobKind kind) => _handlers.TryGetValue(kind, out var h) ? h.Traits : null;

    /// <summary>
    /// Reconciles jobs left Running by a previous process (→ Interrupted), re-queues interrupted jobs whose kind resumes
    /// automatically, prunes old completed jobs, then starts dispatching.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_loop is not null)
        {
            throw new InvalidOperationException("The scheduler is already started.");
        }

        var watch = Stopwatch.StartNew();
        var interrupted = await _store.ReconcileAfterRestartAsync(
            "ArchiveX stopped unexpectedly while this job was running.", cancellationToken).ConfigureAwait(false);
        foreach (var job in interrupted)
        {
            _logger.LogWarning("Job {Job} ({Kind}) was running when ArchiveX stopped; now {State}", job.Id, job.Kind, job.State);
            await RecordAsync(new NewActivity(ActivityCategory.Recovery, ActivityResult.Warning, "job.interrupted",
                $"{job.Kind} was interrupted because ArchiveX stopped unexpectedly.")
            {
                JobId = job.Id,
                Arguments = [job.Kind.ToString(), job.Subject ?? string.Empty],
            }).ConfigureAwait(false);
        }

        var resumed = 0;
        var waiting = await _store.ListAsync(new JobListQuery { States = [JobState.Interrupted] }, cancellationToken).ConfigureAwait(false);
        foreach (var job in waiting)
        {
            if (_handlers.TryGetValue(job.Kind, out var handler) && handler.Traits.Resume == ResumePolicy.Automatic
                && await _store.TransitionAsync(job.Id, new JobTransition(JobState.Interrupted, JobState.Pending)
                {
                    Reason = "Resumed automatically after ArchiveX restarted.",
                }, cancellationToken).ConfigureAwait(false))
            {
                resumed++;
            }
        }

        var pruned = await _store.PruneCompletedAsync(_clock.UtcNow - _options.CompletedRetention, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Job scheduler started in {Elapsed} ms: {Interrupted} interrupted, {Resumed} resumed, {Pruned} old jobs pruned",
            watch.ElapsedMilliseconds, interrupted.Count, resumed, pruned);

        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => RunLoopAsync(_stop.Token), CancellationToken.None);
    }

    /// <summary>
    /// Graceful shutdown: stops dispatching, asks running handlers to stop at their next await/checkpoint and records
    /// them as Interrupted (resumed at next start where safe). Jobs still running when <paramref name="cancellationToken"/>
    /// fires stay Running in the database and are reconciled at the next start, exactly like after a crash.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_stop is null || _loop is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var running in _running.Values)
        {
            running.RequestStop(StopReason.Shutdown);
        }

        var tasks = _running.Values.Select(r => r.Execution).Where(t => t is not null).Cast<Task>().Append(_loop).ToArray();
        try
        {
            await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Scheduler stop timed out with {Count} job(s) still running; they will be reconciled at the next start", _running.Count);
        }
    }

    /// <summary>
    /// Idempotent: the DI container tracks this instance twice (as <see cref="JobScheduler"/> and through the
    /// <see cref="IJobScheduler"/> forward), so host disposal calls this more than once. A second call used to cancel the
    /// already-disposed stop source and throw, which crashed the app on exit (0xC000027B).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await StopAsync(timeout.Token).ConfigureAwait(false);
        }

        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stop?.Dispose();
        }
    }

    /// <summary>
    /// Synchronous disposal (service provider teardown) behaves like the process ending: dispatching stops and running
    /// handlers are cancelled <b>without recording anything</b>. Their rows stay Running and are reconciled as Interrupted
    /// at the next start, exactly like after a crash. The app always calls <see cref="StopAsync"/> first for a graceful
    /// shutdown; this path is what forced termination looks like (and how tests simulate it).
    /// </summary>
    public void Dispose()
    {
        try
        {
            _stop?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        foreach (var running in _running.Values)
        {
            running.Abandon();
        }
    }

    public async Task<JobEnqueueResult> EnqueueAsync(JobRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_handlers.TryGetValue(request.Kind, out var handler))
        {
            throw new InvalidOperationException($"No handler is registered for {request.Kind} jobs.");
        }

        var maxAttempts = Math.Clamp(request.MaxAttempts ?? handler.Traits.DefaultMaxAttempts, 1, 20);
        var result = await _store.EnqueueAsync(new NewJobRecord(request, handler.Traits.ResourceClass, maxAttempts), cancellationToken).ConfigureAwait(false);
        if (!result.Created && request.Priority == JobPriority.User && JobTransitions.CanResume(result.Job.State))
        {
            // Asking again for work that is paused or interrupted means "continue it".
            await ResumeAsync(result.Job.Id, cancellationToken).ConfigureAwait(false);
            result = result with { Job = await _store.GetAsync(result.Job.Id, cancellationToken).ConfigureAwait(false) ?? result.Job };
        }

        if (result.Created)
        {
            _logger.LogInformation("Job {Job} queued: {Kind} priority {Priority}", result.Job.Id, result.Job.Kind, result.Job.Priority);
            Raise(result.Job, null);
        }

        Wake();
        return result;
    }

    public async Task<bool> PauseAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (job is null || GetTraits(job.Kind) is not { CanPause: true })
        {
            return false;
        }

        if (job.State == JobState.Pending)
        {
            return await ChangeAsync(job, new JobTransition(JobState.Pending, JobState.Paused) { Reason = "Paused by the user." }, cancellationToken).ConfigureAwait(false);
        }

        if (job.State == JobState.Running)
        {
            // Persist the request first: if ArchiveX stops before the handler reaches a checkpoint the job is still paused.
            await _store.SetRequestFlagsAsync(id, pauseRequested: true, cancelRequested: null, cancellationToken).ConfigureAwait(false);
            if (_running.TryGetValue(id, out var running))
            {
                running.RequestStop(StopReason.Pause);
            }

            return true;
        }

        return false;
    }

    public async Task<bool> ResumeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (job is null || !JobTransitions.CanResume(job.State))
        {
            return false;
        }

        var changed = await ChangeAsync(job, new JobTransition(job.State, JobState.Pending) { Reason = "Resumed by the user." }, cancellationToken).ConfigureAwait(false);
        Wake();
        return changed;
    }

    public async Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (job is null || !JobTransitions.CanCancel(job.State))
        {
            return false;
        }

        if (job.State == JobState.Running)
        {
            await _store.SetRequestFlagsAsync(id, pauseRequested: null, cancelRequested: true, cancellationToken).ConfigureAwait(false);
            if (_running.TryGetValue(id, out var running))
            {
                running.RequestStop(StopReason.Cancel);
                return true;
            }

            // Running in the database but not executing here (cannot happen after reconciliation; handled for safety).
            return await ChangeAsync(job, new JobTransition(JobState.Running, JobState.Cancelled) { Reason = "Cancelled by the user." }, cancellationToken).ConfigureAwait(false);
        }

        var cancelled = await ChangeAsync(job, new JobTransition(job.State, JobState.Cancelled) { Reason = "Cancelled by the user." }, cancellationToken).ConfigureAwait(false);
        if (cancelled)
        {
            await RecordCancelledAsync(job).ConfigureAwait(false);
        }

        return cancelled;
    }

    public async Task<bool> RetryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var job = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (job is null || !JobTransitions.CanRetry(job.State) || !_handlers.ContainsKey(job.Kind))
        {
            return false;
        }

        var changed = await ChangeAsync(job, new JobTransition(job.State, JobState.Pending)
        {
            Reason = "Retry requested by the user.",
            ResetAttempts = true,
        }, cancellationToken).ConfigureAwait(false);
        Wake();
        return changed;
    }

    public async Task<bool> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var done = await _store.AcknowledgeAsync(id, cancellationToken).ConfigureAwait(false);
        if (done && await _store.GetAsync(id, cancellationToken).ConfigureAwait(false) is { } job)
        {
            Raise(job, null);
        }

        return done;
    }

    public JobProgress? GetLiveProgress(Guid id) => _running.TryGetValue(id, out var r) ? r.Progress : null;

    public async Task<JobRecord> WaitForSettledAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var settled = new TaskCompletionSource<JobRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, JobChangedEventArgs e)
        {
            if (e.Job.Id == id && IsSettled(e.Job.State) && !_running.ContainsKey(id))
            {
                settled.TrySetResult(e.Job);
            }
        }

        JobChanged += OnChanged;
        try
        {
            var current = await _store.GetAsync(id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Job {id} does not exist.");
            if (IsSettled(current.State) && !_running.ContainsKey(id) && !_publishingFinal.ContainsKey(id))
            {
                return current;
            }

            await using var registration = cancellationToken.Register(() => settled.TrySetCanceled(cancellationToken)).ConfigureAwait(false);
            return await settled.Task.ConfigureAwait(false);
        }
        finally
        {
            JobChanged -= OnChanged;
        }
    }

    /// <summary>Asks the dispatcher to look at the queue now.</summary>
    public void Wake() => _wake.Writer.TryWrite(true);

    private static bool IsSettled(JobState state) => state is JobState.Completed or JobState.Failed or JobState.Cancelled or JobState.Paused or JobState.Interrupted;

    private async Task RunLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var wait = _options.IdlePollInterval;
            try
            {
                await DispatchAsync(stop).ConfigureAwait(false);
                if (await _store.GetNextRetryAsync(_clock.UtcNow, stop).ConfigureAwait(false) is { } next)
                {
                    var until = next - _clock.UtcNow;
                    wait = until < TimeSpan.Zero ? TimeSpan.Zero : until < wait ? until : wait;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The dispatcher must survive any failure (for example a briefly unavailable database) and try again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _logger.LogError(ex, "Job dispatch failed; retrying");
                wait = TimeSpan.FromSeconds(1);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(wait);
            try
            {
                await _wake.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false);
                while (_wake.Reader.TryRead(out _))
                {
                }
            }
            catch (OperationCanceledException)
            {
                // Timed out or stopping: re-read the queue / exit.
            }
        }
    }

    private async Task DispatchAsync(CancellationToken stop)
    {
        var runnable = await _store.GetRunnableAsync(_clock.UtcNow, 64, stop).ConfigureAwait(false);
        if (runnable.Count == 0)
        {
            return;
        }

        RequestYieldIfNeeded(runnable);
        foreach (var job in runnable)
        {
            if (stop.IsCancellationRequested)
            {
                return;
            }

            if (_running.ContainsKey(job.Id))
            {
                continue;
            }

            if (!_handlers.TryGetValue(job.Kind, out var handler))
            {
                await ChangeAsync(job, new JobTransition(JobState.Pending, JobState.Failed)
                {
                    Reason = "This version of ArchiveX cannot run this kind of job.",
                    Error = $"No handler for {job.Kind}.",
                }, stop).ConfigureAwait(false);
                continue;
            }

            IReadOnlyCollection<string> locks;
            try
            {
                locks = handler.GetLockKeys(job);
            }
            catch (JobFailedException ex)
            {
                await ChangeAsync(job, new JobTransition(JobState.Pending, JobState.Failed) { Reason = ex.Message, Error = ex.Message }, stop).ConfigureAwait(false);
                continue;
            }

            var resourceClass = (int)handler.Traits.ResourceClass;
            var running = new RunningJob(job.Id, handler, locks);
            lock (_sync)
            {
                if (_usedSlots[resourceClass] >= Capacity(resourceClass) || locks.Any(_heldLocks.Contains))
                {
                    continue;
                }

                _usedSlots[resourceClass]++;
                foreach (var key in locks)
                {
                    _heldLocks.Add(key);
                }

                _running[job.Id] = running;
            }

            var claimed = await TryClaimAsync(job.Id, stop).ConfigureAwait(false);
            if (claimed is null)
            {
                Release(running);
                continue;
            }

            running.Execution = Task.Run(() => ExecuteGuardedAsync(running, claimed), CancellationToken.None);
        }
    }

    private async Task<JobRecord?> TryClaimAsync(Guid id, CancellationToken stop)
    {
        try
        {
            return await _store.TryClaimAsync(id, _clock.UtcNow, stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private int Capacity(int resourceClass) => resourceClass == (int)JobResourceClass.Disk ? _options.DiskSlots : _options.CpuSlots;

    /// <summary>A pausable maintenance job gives its slot to a waiting user job; it is re-queued and continues from its checkpoint.</summary>
    private void RequestYieldIfNeeded(IReadOnlyList<JobRecord> runnable)
    {
        if (!_options.YieldMaintenanceToUserJobs)
        {
            return;
        }

        foreach (var waiting in runnable.Where(j => j.Priority == JobPriority.User && !_running.ContainsKey(j.Id)))
        {
            if (!_handlers.TryGetValue(waiting.Kind, out var handler))
            {
                continue;
            }

            var cls = handler.Traits.ResourceClass;
            lock (_sync)
            {
                if (_usedSlots[(int)cls] < Capacity((int)cls))
                {
                    continue;
                }
            }

            var victim = _running.Values.FirstOrDefault(r => r.Handler.Traits.ResourceClass == cls && r.Handler.Traits.CanPause
                && r.Priority == JobPriority.Maintenance && !r.StopRequested);
            victim?.RequestStop(StopReason.Yield);
        }
    }

    /// <summary>Last line of defence: if even recording the outcome fails (for example during teardown), log it; the row stays
    /// Running and is reconciled as interrupted at the next start.</summary>
    private async Task ExecuteGuardedAsync(RunningJob running, JobRecord job)
    {
        try
        {
            await ExecuteAsync(running, job).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A worker must never fault unobserved; the persisted state is reconciled at the next start.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogError(ex, "Job {Job} ({Kind}): the outcome could not be recorded", job.Id, job.Kind);
            Release(running);
        }
    }

    private async Task ExecuteAsync(RunningJob running, JobRecord job)
    {
        running.Priority = job.Priority;
        var watch = Stopwatch.StartNew();
        var context = new JobContext(job, _store, p => OnProgress(running, job, p), _options.CheckpointInterval, running.Token);
        Raise(job, null);
        _logger.LogInformation("Job {Job} ({Kind}) started, attempt {Attempt}/{Max}", job.Id, job.Kind, job.Attempt, job.MaxAttempts);
        try
        {
            var outcome = await running.Handler.ExecuteAsync(context).ConfigureAwait(false);
            if (running.Abandoned)
            {
                return;
            }

            var completed = await _store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Completed)
            {
                ResultJson = outcome.ResultJson,
                Reason = outcome.Summary,
                Progress = context.LastProgress,
            }, CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("Job {Job} ({Kind}) completed in {Elapsed} ms (recorded: {Recorded})", job.Id, job.Kind, watch.ElapsedMilliseconds, completed);
        }
        catch (Exception) when (running.Abandoned)
        {
            // Teardown without a graceful stop: record nothing (see Dispose).
        }
        catch (OperationCanceledException) when (running.StopReasonValue is { } reason)
        {
            await EndStoppedAsync(job, reason, context.LastProgress).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // see below
        catch (Exception ex) when (running.StopReasonValue is StopReason.Cancel or StopReason.Pause)
#pragma warning restore CA1031
        {
            // Check #2 (CHECK2-036, AUD-022): the user asked to cancel or pause and the handler failed while stopping (for example an
            // I/O error from the operation it was interrupting). The user's decision wins: the job ends Cancelled/Paused — never retried
            // behind the user's back — and the error is kept in the job's history.
            var failure = RetryPolicy.Classify(ex);
            _logger.LogWarning(ex, "Job {Job} ({Kind}) failed while stopping on the user's request ({Code})", job.Id, job.Kind, failure.Code);
            await _store.RecordErrorAsync(job.Id, job.Attempt, JobErrorSeverity.Transient, failure.Code, failure.Message, null, CancellationToken.None).ConfigureAwait(false);
            await EndStoppedAsync(job, running.StopReasonValue!.Value, context.LastProgress).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A handler failure of any kind must end in a recorded Failed/retry state, never crash the worker.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await EndFailedAsync(job, ex, context.LastProgress).ConfigureAwait(false);
        }
        finally
        {
            var publish = !running.Abandoned;
            if (publish)
            {
                _publishingFinal[job.Id] = 0;
            }

            Release(running);
            if (publish)
            {
                try
                {
                    Wake();
                    if (await TryGetAsync(job.Id).ConfigureAwait(false) is { } final)
                    {
                        Raise(final, null);
                    }
                }
                finally
                {
                    _publishingFinal.TryRemove(job.Id, out _);
                }
            }
        }
    }

    private async Task EndStoppedAsync(JobRecord job, StopReason reason, JobProgress? progress)
    {
        var traits = _handlers[job.Kind].Traits;
        var transition = reason switch
        {
            StopReason.Pause => new JobTransition(JobState.Running, JobState.Paused) { Reason = "Paused by the user. Resume continues from the last checkpoint." },
            StopReason.Cancel => new JobTransition(JobState.Running, JobState.Cancelled) { Reason = "Cancelled by the user." },
            StopReason.Yield => new JobTransition(JobState.Running, JobState.Pending) { Reason = "Paused to let a task you started run first; continues automatically." },
            _ => new JobTransition(JobState.Running, JobState.Interrupted)
            {
                Reason = traits.Resume == ResumePolicy.Automatic
                    ? "ArchiveX was closed while this job was running. It continues automatically at the next start."
                    : "ArchiveX was closed while this job was running. Resume it from the Recovery page.",
            },
        };
        var changed = await _store.TransitionAsync(job.Id, transition with { Progress = progress }, CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("Job {Job} ({Kind}) stopped: {Reason} (recorded: {Changed})", job.Id, job.Kind, reason, changed);
        if (changed && reason == StopReason.Cancel)
        {
            await RecordCancelledAsync(job).ConfigureAwait(false);
        }
    }

    private async Task EndFailedAsync(JobRecord job, Exception exception, JobProgress? progress)
    {
        var failure = RetryPolicy.Classify(exception);
        var retry = failure.Transient && job.Attempt < job.MaxAttempts;
        _logger.LogWarning(exception, "Job {Job} ({Kind}) attempt {Attempt}/{Max} failed ({Code}); retry: {Retry}",
            job.Id, job.Kind, job.Attempt, job.MaxAttempts, failure.Code, retry);
        await _store.RecordErrorAsync(job.Id, job.Attempt, retry ? JobErrorSeverity.Transient : JobErrorSeverity.Permanent,
            failure.Code, failure.Message, null, CancellationToken.None).ConfigureAwait(false);

        if (retry)
        {
            var delay = RetryPolicy.Backoff(job.Attempt, _options.RetryBaseDelay, _options.RetryMaxDelay);
            if (exception is JobFailedException { RetryAfter: { } after } && after > delay)
            {
                // Check #2 safety re-audit (round 4, RA-05): three attempts within the backoff (2 s, 4 s) all met the same 30 s decoder
                // cool-down, so the job failed although its text promised it would continue. The retry now waits until it can help.
                delay = after < _options.RetryMaxDelay ? after : _options.RetryMaxDelay;
            }

            await _store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Pending)
            {
                Reason = $"Attempt {job.Attempt} of {job.MaxAttempts} failed; retrying automatically.",
                Error = failure.Message,
                NextAttemptUtc = _clock.UtcNow + delay,
                Progress = progress,
            }, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var reason = failure.Transient
            ? $"Failed after {job.Attempt} attempt(s)."
            : "Failed. Retrying automatically would not help; see the error details.";
        if (await _store.TransitionAsync(job.Id, new JobTransition(JobState.Running, JobState.Failed)
        {
            Reason = reason,
            Error = failure.Message,
            Progress = progress,
        }, CancellationToken.None).ConfigureAwait(false))
        {
            await RecordAsync(new NewActivity(ActivityCategory.Job, ActivityResult.Failed, "job.failed", $"{job.Kind} failed: {failure.Message}")
            {
                JobId = job.Id,
                Arguments = [job.Kind.ToString(), job.Subject ?? string.Empty, failure.Message],
                ErrorDetails = failure.Code,
            }).ConfigureAwait(false);
        }
    }

    private Task RecordCancelledAsync(JobRecord job) =>
        RecordAsync(new NewActivity(ActivityCategory.Job, ActivityResult.Cancelled, "job.cancelled", $"{job.Kind} was cancelled.")
        {
            JobId = job.Id,
            Arguments = [job.Kind.ToString(), job.Subject ?? string.Empty],
        });

    private async Task<bool> ChangeAsync(JobRecord job, JobTransition transition, CancellationToken cancellationToken)
    {
        var changed = await _store.TransitionAsync(job.Id, transition, cancellationToken).ConfigureAwait(false);
        if (changed && await _store.GetAsync(job.Id, cancellationToken).ConfigureAwait(false) is { } updated)
        {
            Raise(updated, null);
        }

        return changed;
    }

    private async Task<JobRecord?> TryGetAsync(Guid id)
    {
        try
        {
            return await _store.GetAsync(id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Could not read job {Job} after it ended", id);
            return null;
        }
    }

    private void Release(RunningJob running)
    {
        lock (_sync)
        {
            if (!_running.TryRemove(running.Id, out _))
            {
                return;
            }

            _usedSlots[(int)running.Handler.Traits.ResourceClass]--;
            foreach (var key in running.Locks)
            {
                _heldLocks.Remove(key);
            }
        }

        running.Dispose();
    }

    private void OnProgress(RunningJob running, JobRecord job, JobProgress progress)
    {
        running.Progress = progress;
        if (running.ShouldPublish(_options.ProgressEventInterval))
        {
            Raise(job with { State = JobState.Running }, progress);
        }
    }

    private void Raise(JobRecord job, JobProgress? progress)
    {
        try
        {
            JobChanged?.Invoke(this, new JobChangedEventArgs(job, progress));
        }
#pragma warning disable CA1031 // An observer's failure must never break job execution.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogError(ex, "A JobChanged observer failed");
        }
    }

    private async Task RecordAsync(NewActivity activity)
    {
        try
        {
            await _activity.RecordAsync(activity, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // History is best effort; the job outcome is already persisted in BackgroundJobs.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogWarning(ex, "Could not record activity {Kind}", activity.Kind);
        }
    }

    private enum StopReason
    {
        Pause,
        Cancel,
        Shutdown,
        Yield,
    }

    private sealed class RunningJob(Guid id, IJobHandler handler, IReadOnlyCollection<string> locks) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Stopwatch _sincePublish = Stopwatch.StartNew();
        private int _stopReason = -1;
        private int _abandoned;

        public Guid Id { get; } = id;

        public IJobHandler Handler { get; } = handler;

        public IReadOnlyCollection<string> Locks { get; } = locks;

        public JobPriority Priority { get; set; }

        public Task? Execution { get; set; }

        public JobProgress? Progress { get; set; }

        public CancellationToken Token => _cts.Token;

        public bool Abandoned => Volatile.Read(ref _abandoned) == 1;

        /// <summary>Process teardown: cancel the handler and record nothing about it.</summary>
        public void Abandon()
        {
            Volatile.Write(ref _abandoned, 1);
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Finished concurrently.
            }
        }

        public bool StopRequested => Volatile.Read(ref _stopReason) >= 0;

        public StopReason? StopReasonValue => Volatile.Read(ref _stopReason) is var r and >= 0 ? (StopReason)r : null;

        /// <summary>The first stop reason wins, except that a user cancel overrides a pending pause, yield or shutdown.</summary>
        public void RequestStop(StopReason reason)
        {
            var previous = reason == StopReason.Cancel
                ? Interlocked.Exchange(ref _stopReason, (int)reason)
                : Interlocked.CompareExchange(ref _stopReason, (int)reason, -1);
            if (previous == -1)
            {
                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Finished concurrently.
                }
            }
        }

        public bool ShouldPublish(TimeSpan interval)
        {
            lock (_sincePublish)
            {
                if (_sincePublish.Elapsed < interval)
                {
                    return false;
                }

                _sincePublish.Restart();
                return true;
            }
        }

        public void Dispose() => _cts.Dispose();
    }
}
