namespace ArchiveX.Domain.Jobs;

/// <summary>Lifecycle state of a persistent background job.</summary>
public enum JobState
{
    Pending = 0,
    Running = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5,

    /// <summary>The process stopped while the job was running; recovery must inspect it.</summary>
    Interrupted = 6,
}
