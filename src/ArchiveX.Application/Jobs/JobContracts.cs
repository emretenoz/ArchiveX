using ArchiveX.Domain.Jobs;

namespace ArchiveX.Application.Jobs;

/// <summary>A request to run durable background work.</summary>
public sealed record JobRequest(JobKind Kind, JobPriority Priority)
{
    /// <summary>Handler-specific input (JSON). Never contains file contents or secrets.</summary>
    public string? PayloadJson { get; init; }

    /// <summary>At most one active job exists per key; enqueuing again returns the existing job.</summary>
    public string? DedupKey { get; init; }

    /// <summary>Short display text, for example a folder name.</summary>
    public string? Subject { get; init; }

    /// <summary>Overrides the handler's default maximum number of attempts (1–20).</summary>
    public int? MaxAttempts { get; init; }
}

/// <summary>Persisted state of a background job (<c>BackgroundJobs</c>).</summary>
public sealed record JobRecord
{
    public required Guid Id { get; init; }

    public required JobKind Kind { get; init; }

    public required JobState State { get; init; }

    public JobPriority Priority { get; init; }

    public JobResourceClass ResourceClass { get; init; }

    public string? DedupKey { get; init; }

    public string? Subject { get; init; }

    public string? PayloadJson { get; init; }

    public string? CheckpointJson { get; init; }

    public string? ResultJson { get; init; }

    /// <summary>Why the job is in its current state (interrupted, paused, waiting for retry, failed...).</summary>
    public string? StateReason { get; init; }

    /// <summary>Last error message (structured history: <see cref="IJobStore.GetErrorsAsync"/>).</summary>
    public string? Error { get; init; }

    public long ItemsDone { get; init; }

    public long? ItemsTotal { get; init; }

    public long BytesDone { get; init; }

    public long? BytesTotal { get; init; }

    public int Attempt { get; init; }

    public int MaxAttempts { get; init; } = 3;

    public DateTimeOffset? NextAttemptUtc { get; init; }

    public bool PauseRequested { get; init; }

    public bool CancelRequested { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? StartedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public DateTimeOffset? UpdatedUtc { get; init; }

    /// <summary>Set when the user dismissed a failed/interrupted job from the recovery list.</summary>
    public DateTimeOffset? AcknowledgedUtc { get; init; }

    /// <summary>Fraction 0–1 from items (preferred) or bytes; null when the total is unknown.</summary>
    public double? Fraction =>
        ItemsTotal is > 0 ? Math.Clamp((double)ItemsDone / ItemsTotal.Value, 0, 1)
        : BytesTotal is > 0 ? Math.Clamp((double)BytesDone / BytesTotal.Value, 0, 1)
        : State == JobState.Completed ? 1 : null;
}

public enum JobErrorSeverity
{
    /// <summary>The attempt failed and will be retried.</summary>
    Transient = 0,

    /// <summary>The job failed and will not be retried automatically.</summary>
    Permanent = 1,

    /// <summary>One unit of work failed (for example one file); the job continued.</summary>
    Item = 2,
}

/// <summary>A structured failure record (<c>JobErrors</c>).</summary>
public sealed record JobErrorRecord(
    long Id,
    Guid JobId,
    int Attempt,
    DateTimeOffset OccurredUtc,
    JobErrorSeverity Severity,
    string Code,
    string Message,
    string? Target);

/// <summary>Progress of a job, persisted with checkpoints and published live while it runs.</summary>
public sealed record JobProgress(long ItemsDone, long? ItemsTotal, long BytesDone, long? BytesTotal, string? Detail = null);

public sealed record JobCounts(int Pending, int Running, int Paused, int Interrupted, int Failed, int Completed, int Cancelled)
{
    public int Active => Pending + Running + Paused + Interrupted;
}

public sealed record JobListQuery
{
    /// <summary>Empty means every state.</summary>
    public IReadOnlyList<JobState> States { get; init; } = [];

    public JobKind? Kind { get; init; }

    /// <summary>When true, acknowledged jobs are left out.</summary>
    public bool ExcludeAcknowledged { get; init; }

    public int Limit { get; init; } = 200;
}

/// <summary>Result of an enqueue: <see cref="Created"/> is false when an active duplicate was returned instead.</summary>
public sealed record JobEnqueueResult(JobRecord Job, bool Created);

/// <summary>Values applied together with a state change.</summary>
public sealed record JobTransition(JobState From, JobState To)
{
    public string? Reason { get; init; }

    public string? Error { get; init; }

    public string? ResultJson { get; init; }

    public DateTimeOffset? NextAttemptUtc { get; init; }

    public JobProgress? Progress { get; init; }

    /// <summary>Starts counting attempts again (user retry).</summary>
    public bool ResetAttempts { get; init; }

    /// <summary>Drops the checkpoint so the job starts over (user retry of a failed job).</summary>
    public bool ClearCheckpoint { get; init; }
}

public sealed record NewJobRecord(
    JobRequest Request,
    JobResourceClass ResourceClass,
    int MaxAttempts);

/// <summary>Persistence of background jobs. Every state change is conditional on the expected current state.</summary>
public interface IJobStore
{
    Task<JobEnqueueResult> EnqueueAsync(NewJobRecord job, CancellationToken cancellationToken = default);

    Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JobRecord>> ListAsync(JobListQuery query, CancellationToken cancellationToken = default);

    Task<JobCounts> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>Pending jobs that are due (no retry delay pending), highest priority first, oldest first.</summary>
    Task<IReadOnlyList<JobRecord>> GetRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

    /// <summary>Earliest retry time among pending jobs that are not due yet.</summary>
    Task<DateTimeOffset?> GetNextRetryAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Atomically moves a due Pending job to Running and counts the attempt. Null when it lost a race.</summary>
    Task<JobRecord?> TryClaimAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Applies a state change only if the job is still in <see cref="JobTransition.From"/>.</summary>
    Task<bool> TransitionAsync(Guid id, JobTransition transition, CancellationToken cancellationToken = default);

    /// <summary>Saves progress and (optionally) a checkpoint while the job is Running.</summary>
    Task<bool> SaveProgressAsync(Guid id, JobProgress progress, string? checkpointJson, CancellationToken cancellationToken = default);

    Task SetRequestFlagsAsync(Guid id, bool? pauseRequested, bool? cancelRequested, CancellationToken cancellationToken = default);

    Task RecordErrorAsync(Guid id, int attempt, JobErrorSeverity severity, string code, string message, string? target, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JobErrorRecord>> GetErrorsAsync(Guid id, int limit, CancellationToken cancellationToken = default);

    Task<bool> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Startup reconciliation: jobs left Running by a process that stopped become Interrupted (or Paused/Cancelled when that
    /// was requested before the stop). Returns the jobs that were changed.
    /// </summary>
    Task<IReadOnlyList<JobRecord>> ReconcileAfterRestartAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>Removes Completed jobs (and their error rows) finished before <paramref name="olderThan"/>.</summary>
    Task<int> PruneCompletedAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default);
}

/// <summary>What happens to a job of this kind after ArchiveX stopped while it was running.</summary>
public enum ResumePolicy
{
    /// <summary>Queued again automatically; the handler continues from its checkpoint (idempotent work).</summary>
    Automatic = 0,

    /// <summary>Stays Interrupted until the user resumes it (Recovery page).</summary>
    UserDecision = 1,
}

/// <summary>Static facts about a job kind, declared by its handler.</summary>
public sealed record JobTraits(JobResourceClass ResourceClass)
{
    /// <summary>Pause stops at the next checkpoint; resume continues from it.</summary>
    public bool CanPause { get; init; }

    public ResumePolicy Resume { get; init; } = ResumePolicy.Automatic;

    public int DefaultMaxAttempts { get; init; } = 3;
}

/// <summary>Outcome of a handler run. The handler returns only after it verified its effects.</summary>
public sealed record JobOutcome(string? ResultJson, string? Summary = null)
{
    public static JobOutcome Empty { get; } = new(ResultJson: null);
}

/// <summary>Executes one kind of job. Implementations must be safe to re-run from their last checkpoint.</summary>
public interface IJobHandler
{
    JobKind Kind { get; }

    JobTraits Traits { get; }

    /// <summary>Exclusive locks the job needs (for example <c>vault</c> or <c>source:{id}</c>). Jobs sharing a key never overlap.</summary>
    IReadOnlyCollection<string> GetLockKeys(JobRecord job);

    Task<JobOutcome> ExecuteAsync(JobContext context);
}

/// <summary>Lock keys shared by handlers.</summary>
public static class JobLocks
{
    /// <summary>Whole-vault operations (verification, imports, staging cleanup).</summary>
    public const string Vault = "vault";

    /// <summary>Operations that need a stable database (checks, backups, index rebuild).</summary>
    public const string Database = "database";

    public static string Source(Guid sourceId) => "source:" + sourceId.ToString("D");
}

/// <summary>Live change notification. Raised on a background thread.</summary>
public sealed class JobChangedEventArgs(JobRecord job, JobProgress? liveProgress) : EventArgs
{
    public JobRecord Job { get; } = job;

    public JobProgress? LiveProgress { get; } = liveProgress;
}

/// <summary>A job failed in a way that is known to be transient (retry) or permanent (do not retry).</summary>
public class JobFailedException : Exception
{
    public JobFailedException()
    {
    }

    public JobFailedException(string message)
        : base(message)
    {
    }

    public JobFailedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public JobFailedException(string code, string message, bool transient, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Transient = transient;
    }

    public string Code { get; } = "job.failed";

    public bool Transient { get; }

    /// <summary>
    /// For a transient failure: retrying sooner than this cannot help (for example a decoder paused for a cool-down). The automatic
    /// retry waits at least this long (never longer than the scheduler's maximum retry delay).
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>Queue, control and observe background jobs.</summary>
public interface IJobScheduler
{
    event EventHandler<JobChangedEventArgs>? JobChanged;

    bool IsRunning { get; }

    /// <exception cref="InvalidOperationException">No handler is registered for the kind.</exception>
    Task<JobEnqueueResult> EnqueueAsync(JobRequest request, CancellationToken cancellationToken = default);

    Task<bool> PauseAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> ResumeAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Queues a Failed or Cancelled job again (fresh attempt counter, continues from its checkpoint when it has one).</summary>
    Task<bool> RetryAsync(Guid id, CancellationToken cancellationToken = default);

    Task<bool> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Progress of a running job as last reported (more recent than the persisted checkpoint).</summary>
    JobProgress? GetLiveProgress(Guid id);

    JobTraits? GetTraits(JobKind kind);

    /// <summary>Completes when the job reaches a terminal state, Paused or Interrupted.</summary>
    Task<JobRecord> WaitForSettledAsync(Guid id, CancellationToken cancellationToken = default);
}
