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

    /// <summary>Phase 20 (ADR-151): give referenced files new names in their own folders (bulk rename from a template). One rename per file.</summary>
    Rename = 4,

    /// <summary>
    /// Phase 20 (ADR-152): reverse the reversible rows of a finished operation — each moved or renamed file is renamed back, after its
    /// identity and content facts are re-checked. Undoing an undo is "redo". Never reverses copies, Recycle Bin removals or cross-volume moves.
    /// </summary>
    Undo = 5,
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

    // Phase 20 (ADR-151, ADR-152).

    /// <summary>Rename: the template gives this file the name it already has.</summary>
    NameUnchanged = 28,

    /// <summary>Rename: this file's new name is the old name of another file of the batch, and that file's new name is this one's (a cycle).</summary>
    RenameCycle = 29,

    /// <summary>Rename: a token of the template has no value for this file (for example no capture date).</summary>
    TokenUnavailable = 30,

    /// <summary>Undo: this row changed something that ArchiveX cannot reverse (a copy, a Recycle Bin removal, a cross-volume move).</summary>
    NotUndoable = 31,

    /// <summary>Undo: the file was moved, renamed, replaced or changed after the operation; reversing it could overwrite newer work.</summary>
    ChangedSinceOperation = 32,

    /// <summary>Check #2 (CHECK2-023): rename would give this file a program or script type it did not have (for example README → README.cmd).</summary>
    ExecutableExtension = 33,

    /// <summary>
    /// Check #2 safety re-audit (RA-06): Windows reported a file of this drive as recycled, but it was not in the Recycle Bin (it may have
    /// been deleted permanently by a setting ArchiveX could not see). On the row it happened to, the content is safe elsewhere (the verified
    /// copy, or the duplicate kept); every later row of the operation on that drive keeps its file and is not sent to the Recycle Bin.
    /// </summary>
    NotInRecycleBin = 34,

    /// <summary>ADR-171: the file is, or would go, in a system folder, ArchiveX's own folders or a folder excluded from the library.</summary>
    ProtectedLocation = 35,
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

/// <summary>Whether a kind of operation has a tested reversal path (Phase 20 command model, ADR-152).</summary>
public enum Reversibility
{
    /// <summary>No reversal path: shown as "cannot be undone" and confirmed explicitly before it runs.</summary>
    NotReversible = 0,

    /// <summary>Every row that ran can be reversed (rename, undo/redo).</summary>
    Reversible = 1,

    /// <summary>Some rows can be reversed (same-volume moves), others not (cross-volume moves: the original is in the Recycle Bin).</summary>
    PartlyReversible = 2,
}

/// <summary>
/// The command model of Phase 20 (ADR-152): each operation kind declares whether it is reversible, and each journal row whether it can
/// be reversed. Only one reversal exists: renaming a file back to where a same-volume rename put it, after re-checking its identity.
/// </summary>
public static class OperationCommands
{
    public static Reversibility ReversibilityOf(FileOperationKind kind) => kind switch
    {
        FileOperationKind.Rename or FileOperationKind.Undo => Reversibility.Reversible,
        FileOperationKind.Move => Reversibility.PartlyReversible,
        _ => Reversibility.NotReversible,
    };

    /// <summary>
    /// True for a row of a finished operation that has a tested reversal path: a same-volume rename (move, bulk rename, undo) that
    /// succeeded. Copies (the new file could hold later work), Recycle Bin removals and cross-volume moves (the original is in the
    /// Recycle Bin) are not reversed by ArchiveX.
    /// </summary>
    public static bool IsReversible(FileOperationKind kind, OperationItemAction action, OperationItemOutcome outcome) =>
        ReversibilityOf(kind) != Reversibility.NotReversible && action == OperationItemAction.Rename && outcome == OperationItemOutcome.Succeeded;

    /// <summary>True for a row that changed the disk but cannot be reversed (shown as "cannot be undone" in an undo preview).</summary>
    public static bool IsIrreversibleChange(FileOperationKind kind, OperationItemAction action, OperationItemOutcome outcome) =>
        OperationSteps.ChangedDisk(outcome) && !IsReversible(kind, action, outcome);
}

/// <summary>Counts of row outcomes; <see cref="NotStarted"/> includes rows without an outcome when the job has ended.</summary>
public sealed record OperationCounts(int Total, int Succeeded, int Skipped, int Failed, int NotStarted, int RolledBack, int SourceKept, int Blocked, int Unfinished)
{
    public static OperationCounts Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0);

    /// <summary>
    /// Check #2 safety re-audit (RA-06): succeeded rows that carry an issue (for example the original was not found in the Recycle Bin
    /// afterwards). Included in <see cref="Succeeded"/>; such an operation is not a complete success.
    /// </summary>
    public int Warnings { get; init; }

    /// <summary>True only when every row succeeded without a warning. A partly completed batch is never reported as a success.</summary>
    public bool IsCompleteSuccess => Total > 0 && Succeeded == Total && Warnings == 0;

    public bool HasProblems => Failed + Blocked + SourceKept + Warnings > 0;
}
