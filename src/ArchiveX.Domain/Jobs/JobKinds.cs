namespace ArchiveX.Domain.Jobs;

/// <summary>
/// Kinds of durable background work. Values are persisted (<c>BackgroundJobs.job_type</c> stores the name,
/// <c>kind</c> the number) and pinned by tests. Short UI operations (thumbnails, previews) are not jobs.
/// </summary>
public enum JobKind
{
    FolderScan = 1,
    ManagedImport = 2,
    BlobVerification = 3,
    DatabaseCheck = 4,
    DuplicateAnalysis = 5,
    SearchIndexRebuild = 6,
    CacheMaintenance = 7,

    /// <summary>Phase 10: put missing or damaged vault blobs back from a copy the user designated (SHA-256 verified).</summary>
    BlobRestore = 8,

    /// <summary>Phase 12: opt-in local text extraction into the search index, or clearing the extracted text.</summary>
    ContentIndex = 9,

    /// <summary>Phase 13: local media analysis (technical facts, embedded metadata, fingerprints, groups), or clearing it.</summary>
    MediaAnalysis = 10,

    /// <summary>Phase 15: a folder removed while it still had catalogued files: its items go to Trash in batches (files untouched).</summary>
    SourceRemoval = 11,

    /// <summary>Phase 14: a rule run (dry run or real run) over catalog metadata only; resumable from its journal cursor.</summary>
    AutomationRun = 12,

    /// <summary>Phase 14: undo of a real rule run (restores the previous values; never overwrites a newer change).</summary>
    AutomationRevert = 13,

    /// <summary>Phase 17: a classifier plugin run over item metadata; its labels replace the plugin's previous labels only on success.</summary>
    PluginClassification = 14,

    /// <summary>Phase 19: an approved copy, move or Recycle Bin plan, executed row by row from its journal (FileOperationItems).</summary>
    FileOperation = 15,
}

/// <summary>Scheduling priority. User-initiated work always runs before maintenance.</summary>
public enum JobPriority
{
    Maintenance = 0,
    Normal = 1,
    User = 2,
}

/// <summary>Which pool of worker slots a job consumes.</summary>
public enum JobResourceClass
{
    /// <summary>Large sequential reads/writes (imports, verification, hashing). Few slots: HDD friendly.</summary>
    Disk = 0,

    /// <summary>Mostly CPU or database work.</summary>
    Cpu = 1,
}

/// <summary>Allowed state changes of a background job. Anything else is a programming error or a lost race.</summary>
public static class JobTransitions
{
    public static bool IsActive(JobState state) => state is JobState.Pending or JobState.Running or JobState.Paused or JobState.Interrupted;

    public static bool IsTerminal(JobState state) => state is JobState.Completed or JobState.Failed or JobState.Cancelled;

    public static bool IsAllowed(JobState from, JobState to) => (from, to) switch
    {
        (JobState.Pending, JobState.Running or JobState.Paused or JobState.Cancelled) => true,
        // Running → Pending: scheduled retry after a transient failure, or a graceful shutdown with a saved checkpoint.
        (JobState.Running, JobState.Completed or JobState.Failed or JobState.Cancelled or JobState.Paused or JobState.Pending or JobState.Interrupted) => true,
        (JobState.Paused, JobState.Pending or JobState.Cancelled) => true,
        (JobState.Interrupted, JobState.Pending or JobState.Cancelled or JobState.Failed) => true,
        // User retry of a finished job.
        (JobState.Failed or JobState.Cancelled, JobState.Pending) => true,
        _ => false,
    };

    public static bool CanPause(JobState state) => state is JobState.Pending or JobState.Running;

    public static bool CanResume(JobState state) => state is JobState.Paused or JobState.Interrupted;

    public static bool CanCancel(JobState state) => IsActive(state);

    public static bool CanRetry(JobState state) => state is JobState.Failed or JobState.Cancelled;
}
