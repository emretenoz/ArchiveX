namespace ArchiveX.Domain.FileOperations;

// Phase 19 (ADR-143 … ADR-148, docs/FILE_OPERATIONS.md). Every value below is persisted in FileOperations / FileOperationItems
// (schema 12) and pinned by FileOperationContractTests: changing a number would reinterpret stored journals.

/// <summary>What the user asked for. One plan has one kind.</summary>
public enum FileOperationKind
{
    /// <summary>Copy files to a folder. The originals are only read.</summary>
    Copy = 1,

    /// <summary>Move referenced files to a folder of a registered source (rename on one volume; copy → verify → Recycle Bin across volumes).</summary>
    Move = 2,

    /// <summary>Send extra copies of duplicate files to the Windows Recycle Bin after both copies are re-verified by SHA-256.</summary>
    Recycle = 3,
}

/// <summary>What happens when a destination name is already taken (on disk, in the catalog, or by another row of the same plan).</summary>
public enum ConflictPolicy
{
    /// <summary>Leave the file where it is and report it. The default.</summary>
    Skip = 0,

    /// <summary>Use the next free name of the form <c>name (2).ext</c>. Nothing is ever overwritten.</summary>
    KeepBoth = 1,
}

/// <summary>Life of a plan record. Running, paused and interrupted are the states of its job, not of the plan.</summary>
public enum FileOperationState
{
    /// <summary>Previewed, not approved: nothing on disk changes while a plan is in this state.</summary>
    Planned = 0,

    /// <summary>The user approved the exact rows of the preview; the job executes them.</summary>
    Approved = 1,

    /// <summary>Every row has an outcome (or the rest was rolled back).</summary>
    Finished = 2,

    /// <summary>The preview was closed without approval; its rows are deleted.</summary>
    Discarded = 3,
}

/// <summary>The action the planner chose for one row. The executor performs exactly this action or reports why it did not.</summary>
public enum OperationItemAction
{
    /// <summary>Nothing will be done; <see cref="OperationIssue"/> says why (shown in the preview).</summary>
    Skip = 0,

    /// <summary>Stage a copy next to the destination, verify it by SHA-256, rename it into place. The source is only read.</summary>
    Copy = 1,

    /// <summary>Same-volume move: one rename of the file (never a copy and delete).</summary>
    Rename = 2,

    /// <summary>Cross-volume move: <see cref="Copy"/>, then the source goes to the Recycle Bin, then the catalog follows.</summary>
    CopyThenRecycle = 3,

    /// <summary>Duplicate clean-up: re-hash this copy and the surviving copy, then send this one to the Recycle Bin.</summary>
    Recycle = 4,
}

/// <summary>
/// Durable progress of one row. A step is written to the journal only after its effect on disk is complete (or, for
/// <see cref="Prepared"/>, before the one effect it announces), so a restart can tell exactly which effects exist.
/// </summary>
public enum OperationItemStep
{
    /// <summary>Nothing done. A deterministic staging name may exist from an interrupted copy; it is ArchiveX's and is removed.</summary>
    Pending = 0,

    /// <summary>Copy kinds: the staging file is complete and its SHA-256 equals the source's (recorded). Rename: the intent is recorded.
    /// Recycle: both copies were re-hashed and matched.</summary>
    Prepared = 1,

    /// <summary>The verified staging file was renamed to its final name (its file id is recorded). The source is untouched.</summary>
    Committed = 2,

    /// <summary>The source is in the Recycle Bin (or, for a rename, no longer at its old path). Only the catalog is left.</summary>
    SourceRemoved = 3,

    /// <summary>Catalog reconciled in the same transaction as this step; the row has its final outcome.</summary>
    Done = 4,
}

/// <summary>Final result of one row.</summary>
public enum OperationItemOutcome
{
    /// <summary>Not finished yet (or not started when the job ended).</summary>
    None = 0,

    Succeeded = 1,

    /// <summary>Not done because of a planned or newly found condition (conflict, change, offline). Nothing changed.</summary>
    Skipped = 2,

    /// <summary>An error stopped this row; nothing of it remains except what the outcome text says. Other rows continue.</summary>
    Failed = 3,

    /// <summary>The operation was rolled back or ended before this row started.</summary>
    NotStarted = 4,

    /// <summary>Started, then undone by a roll-back (ArchiveX's own copy removed or the rename reversed). The source was never changed.</summary>
    RolledBack = 5,

    /// <summary>Move: the verified copy exists at the destination but the original was kept (no Recycle Bin, or it changed).</summary>
    SourceKept = 6,

    /// <summary>The journal and the disk disagree in a way ArchiveX does not resolve on its own. Nothing is deleted; review needed.</summary>
    Blocked = 7,
}

/// <summary>Why a row was skipped, failed, kept its source or was blocked. Shown per row in the preview and the result.</summary>
public enum OperationIssue
{
    None = 0,
    SourceOffline = 1,
    SourceMissing = 2,
    SourceIsLink = 3,
    SourceChanged = 4,
    DestinationExists = 5,
    DuplicateTargetInBatch = 6,
    SameLocation = 7,
    InsufficientSpace = 8,
    AccessDenied = 9,
    DiskFull = 10,
    InvalidName = 11,
    PathTooLong = 12,
    Locked = 13,
    NotReferenced = 14,
    LastCopy = 15,
    NoRecycleBin = 16,
    ContentChanged = 17,
    VerificationFailed = 18,
    DestinationChanged = 19,
    ReadOnlyStorage = 20,
    IoError = 21,
    HashNotCurrent = 22,
    NoAvailableCopy = 23,
    DestinationUnavailable = 24,
    CatalogConflict = 25,
    RecycleDeclined = 26,
    ItemTrashed = 27,
}

/// <summary>Allowed journal steps. Anything else is a programming error or a lost race, and the store refuses it.</summary>
public static class OperationSteps
{
    /// <summary>The steps an action passes through, in order (Done always last).</summary>
    public static IReadOnlyList<OperationItemStep> PathOf(OperationItemAction action) => action switch
    {
        OperationItemAction.Copy => [OperationItemStep.Pending, OperationItemStep.Prepared, OperationItemStep.Done],
        OperationItemAction.Rename => [OperationItemStep.Pending, OperationItemStep.Prepared, OperationItemStep.SourceRemoved, OperationItemStep.Done],
        OperationItemAction.CopyThenRecycle => [OperationItemStep.Pending, OperationItemStep.Prepared, OperationItemStep.Committed, OperationItemStep.SourceRemoved, OperationItemStep.Done],
        OperationItemAction.Recycle => [OperationItemStep.Pending, OperationItemStep.Prepared, OperationItemStep.SourceRemoved, OperationItemStep.Done],
        _ => [OperationItemStep.Pending, OperationItemStep.Done],
    };

    /// <summary>
    /// True when <paramref name="to"/> may follow <paramref name="from"/> for <paramref name="action"/>: the next step of its path,
    /// <see cref="OperationItemStep.Done"/> from any step (a final outcome), or back to Pending from Prepared (a staging copy that
    /// failed re-verification after a restart is discarded and redone).
    /// </summary>
    public static bool IsAllowed(OperationItemAction action, OperationItemStep from, OperationItemStep to)
    {
        if (to == OperationItemStep.Done)
        {
            return from != OperationItemStep.Done;
        }

        if (from == OperationItemStep.Prepared && to == OperationItemStep.Pending)
        {
            return action is OperationItemAction.Copy or OperationItemAction.CopyThenRecycle;
        }

        var path = PathOf(action);
        var i = IndexOf(path, from);
        return i >= 0 && i + 1 < path.Count && path[i + 1] == to;
    }

    /// <summary>
    /// True once the original can no longer be assumed to be at its old path: from here a roll-back finishes forward (records the
    /// new place) instead of undoing, because undoing would need the Recycle Bin or would touch the only copy.
    /// </summary>
    public static bool SourceGone(OperationItemStep step) => step >= OperationItemStep.SourceRemoved;

    /// <summary>True for outcomes that changed something on disk that is still there.</summary>
    public static bool ChangedDisk(OperationItemOutcome outcome) => outcome is OperationItemOutcome.Succeeded or OperationItemOutcome.SourceKept;

    private static int IndexOf(IReadOnlyList<OperationItemStep> path, OperationItemStep step)
    {
        for (var i = 0; i < path.Count; i++)
        {
            if (path[i] == step)
            {
                return i;
            }
        }

        return -1;
    }
}

/// <summary>Counts of row outcomes; <see cref="NotStarted"/> includes rows without an outcome when the job has ended.</summary>
public sealed record OperationCounts(int Total, int Succeeded, int Skipped, int Failed, int NotStarted, int RolledBack, int SourceKept, int Blocked, int Unfinished)
{
    public static OperationCounts Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>True only when every row succeeded. A partly completed batch is never reported as a success.</summary>
    public bool IsCompleteSuccess => Total > 0 && Succeeded == Total;

    public bool HasProblems => Failed + Blocked + SourceKept > 0;
}
