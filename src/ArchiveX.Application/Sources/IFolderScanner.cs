namespace ArchiveX.Application.Sources;

public enum ScanOutcome
{
    Completed = 0,
    CompletedWithErrors = 1,

    /// <summary>The volume is not connected (or went away during the scan). Nothing was marked missing or deleted.</summary>
    SourceOffline = 2,

    /// <summary>The volume is present but the source folder is not.</summary>
    SourceMissing = 3,

    /// <summary>Cancelled. Work committed so far is kept; nothing was marked missing.</summary>
    Cancelled = 4,

    /// <summary>Phase 15: another drive or folder answers at the registered path. Nothing was scanned; files are Offline.</summary>
    IdentityMismatch = 5,

    /// <summary>Phase 15: Windows denies access to the folder. Files are Inaccessible; nothing was marked missing.</summary>
    SourceInaccessible = 6,

    /// <summary>Phase 15: the folder was removed from ArchiveX; nothing was scanned.</summary>
    SourceRemoved = 7,
}

public sealed record ScanProgress(long FilesSeen, long Added, string? CurrentDirectory);

public sealed record ScanError(string Path, string Message);

public sealed record ScanResult(
    Guid SourceId,
    ScanOutcome Outcome,
    long FilesSeen,
    long Added,
    long Updated,
    long Moved,
    long MarkedMissing,
    long MarkedInaccessible,
    long Excluded,
    long SkippedLinks,
    IReadOnlyList<ScanError> Errors,
    long ErrorCount,
    TimeSpan Duration)
{
    /// <summary>Phase 15: the storage disappeared while the scan ran; the scan stopped before reconciliation.</summary>
    public bool DisconnectedDuringScan { get; init; }

    /// <summary>Phase 15: catalogued paths rewritten from the old root of a relocated source before the walk.</summary>
    public long Relocated { get; init; }

    /// <summary>Phase 15: the scan continued a paused or interrupted one.</summary>
    public bool Resumed { get; init; }

    /// <summary>Phase 15: moves recognised by file ID (subset of <see cref="Moved"/>).</summary>
    public long MovedByFileId { get; init; }
}

/// <summary>Phase 15: resumable scan state (ADR-110). Saved at directory boundaries after every batch before it was committed.</summary>
public sealed record ScanCheckpoint
{
    public required long ScanNumber { get; init; }

    /// <summary>Folders still to list (the walk's stack, bottom first).</summary>
    public IReadOnlyList<string> Pending { get; init; } = [];

    /// <summary>New files held back as possible renames of known files.</summary>
    public IReadOnlyList<ScannedFile> MoveCandidates { get; init; } = [];

    /// <summary>Folders that could not be listed (their files become Inaccessible, never Missing).</summary>
    public IReadOnlyList<string> Inaccessible { get; init; } = [];

    public long FilesSeen { get; init; }

    public long Added { get; init; }

    public long Updated { get; init; }

    public long Excluded { get; init; }

    public long SkippedLinks { get; init; }

    public long ErrorCount { get; init; }

    public IReadOnlyList<ScanError> Errors { get; init; } = [];

    /// <summary>Limits: a larger walk saves no checkpoint (it restarts from the last saved one, which is always safe).</summary>
    public const int MaxPending = 10_000;

    public const int MaxMoveCandidates = 5_000;
}

/// <summary>Optional controls for a scan run as a job: progress, resume and checkpoint saving.</summary>
public sealed record ScanControl
{
    public IProgress<ScanProgress>? Progress { get; init; }

    public ScanCheckpoint? ResumeFrom { get; init; }

    /// <summary>Called at directory boundaries when <see cref="CheckpointInterval"/> has elapsed (after pending batches committed).</summary>
    public Func<ScanCheckpoint, Task>? SaveCheckpoint { get; init; }

    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Non-destructive reconciliation scan of a registered folder. Files are only read for metadata
/// (no content is opened), links and junctions are not followed, and one unreadable entry never
/// fails the whole scan. Re-running a scan is always safe.
/// </summary>
public interface IFolderScanner
{
    Task<ScanResult> ScanAsync(Guid sourceId, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Phase 15: a scan that can save checkpoints and resume from one (pausable scans).</summary>
    Task<ScanResult> RunAsync(Guid sourceId, ScanControl control, CancellationToken cancellationToken = default);
}
