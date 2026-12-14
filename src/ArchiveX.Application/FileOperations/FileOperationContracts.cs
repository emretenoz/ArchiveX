using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.FileOperations;

// Phase 19 (ADR-143 … ADR-148, docs/FILE_OPERATIONS.md): plan → preview → approve → execute → verify → record.

/// <summary>One thing the user selected: an item (copy, move) or one physical copy of it (Recycle Bin clean-up).</summary>
public sealed record OperationTarget(Guid ItemId, Guid? LocationId = null);

/// <summary>What the user asked for, before planning. Nothing here is an authorization: only approving the resulting plan is.</summary>
public sealed record FileOperationRequest(FileOperationKind Kind, IReadOnlyList<OperationTarget> Targets)
{
    /// <summary>Destination folder for copy and move; must be null for Recycle.</summary>
    public string? Destination { get; init; }

    public ConflictPolicy Policy { get; init; } = ConflictPolicy.Skip;

    /// <summary>Phase 20: the naming rules of a <see cref="FileOperationKind.Rename"/> request (required for it, refused for others).</summary>
    public RenameSpec? Rename { get; init; }

    /// <summary>Phase 20: the finished operation an <see cref="FileOperationKind.Undo"/> request reverses (no targets are given).</summary>
    public Guid? UndoOf { get; init; }
}

/// <summary>A catalogued physical copy, as the planner needs it.</summary>
public sealed record CandidateLocation(
    Guid LocationId,
    StorageKind Kind,
    Guid? SourceId,
    string? Path,
    string? BlobHash,
    AvailabilityStatus Availability,
    long SizeBytes,
    DateTimeOffset? LastWriteUtc)
{
    /// <summary>SHA-256 stored for this location, only while it was computed for the location's current size and write time.</summary>
    public string? CurrentHash { get; init; }

    public string? FileId { get; init; }

    public long? VolumeSerial { get; init; }
}

/// <summary>An item and its physical copies.</summary>
public sealed record OperationCandidate(Guid ItemId, string DisplayName, bool Trashed, IReadOnlyList<CandidateLocation> Locations);

/// <summary>A registered referenced folder, as far as file operations care.</summary>
public sealed record OperationSourceInfo(Guid Id, string RootPath, SourceState State, bool? IsReadOnly)
{
    public bool IsUsable => State == SourceState.Available && IsReadOnly != true;
}

/// <summary>Another physical copy of the same content that stays when a duplicate goes to the Recycle Bin.</summary>
public sealed record SurvivorCopy(string Path, bool Managed, Guid? LocationId);

/// <summary>One planned row. The preview shows these rows; the job executes these rows and nothing else.</summary>
public record PlannedItem
{
    public required int Seq { get; init; }

    public Guid? ItemId { get; init; }

    public Guid? LocationId { get; init; }

    public required string DisplayName { get; init; }

    public required OperationItemAction Action { get; init; }

    /// <summary>Why a row is skipped, or a warning for a row that will run (for example no Recycle Bin: the original is kept).</summary>
    public OperationIssue Issue { get; init; }

    /// <summary>True when the destination name was changed to avoid a conflict (Keep both).</summary>
    public bool Renamed { get; init; }

    public string? SourcePath { get; init; }

    public Guid? SourceSourceId { get; init; }

    /// <summary>Size, write time and file id the planner saw. Any difference at execution time skips the row (source changed).</summary>
    public long? SourceSize { get; init; }

    public DateTimeOffset? SourceWriteUtc { get; init; }

    public string? SourceFileId { get; init; }

    public long? SourceVolumeSerial { get; init; }

    public string? DestinationPath { get; init; }

    /// <summary>Recycle: the copy that stays (re-hashed before this one is removed).</summary>
    public string? KeepPath { get; init; }

    /// <summary>Recycle: the SHA-256 both copies must still have.</summary>
    public string? ExpectedHash { get; init; }

    /// <summary>
    /// Phase 20: the registered folder the file lands in, for plans without one destination folder (rename, undo). Null for Phase 19
    /// plans, whose rows all land in <see cref="FileOperationPlan.DestinationSourceId"/>.
    /// </summary>
    public Guid? DestinationSourceId { get; init; }

    /// <summary>Phase 20 rename: this row was added because it is a related file (same folder and name, other extension) of a selected one.</summary>
    public bool Related { get; init; }
}

/// <summary>A plan as the planner produced it (and as it is stored before approval).</summary>
public sealed record FileOperationPlan
{
    public required Guid Id { get; init; }

    public required FileOperationKind Kind { get; init; }

    public ConflictPolicy Policy { get; init; }

    public string? Destination { get; init; }

    public Guid? DestinationSourceId { get; init; }

    public required IReadOnlyList<PlannedItem> Items { get; init; }

    /// <summary>Bytes the job will copy (copies and cross-volume moves).</summary>
    public long BytesPlanned { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>Every source folder the plan reads or writes (the job holds their scan locks).</summary>
    public IReadOnlyList<Guid> SourceIds { get; init; } = [];

    /// <summary>Phase 20 undo: the operation this plan reverses.</summary>
    public Guid? ReversesOperationId { get; init; }

    /// <summary>Phase 20 undo: the kind of the operation being reversed (an undo of an undo is shown as "redo").</summary>
    public FileOperationKind? ReversesKind { get; init; }
}

/// <summary>Counts by planned action and by issue, for the preview header.</summary>
public sealed record PlanSummary(int Total, int Copies, int Renames, int CrossVolumeMoves, int Recycles, int Skipped, int Renamed, long BytesPlanned,
    IReadOnlyDictionary<OperationIssue, int> Issues)
{
    public int WillRun => Total - Skipped;

    public static PlanSummary Of(FileOperationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var issues = plan.Items.Where(i => i.Issue != OperationIssue.None).GroupBy(i => i.Issue).ToDictionary(g => g.Key, g => g.Count());
        return new PlanSummary(plan.Items.Count,
            plan.Items.Count(i => i.Action == OperationItemAction.Copy),
            plan.Items.Count(i => i.Action == OperationItemAction.Rename),
            plan.Items.Count(i => i.Action == OperationItemAction.CopyThenRecycle),
            plan.Items.Count(i => i.Action == OperationItemAction.Recycle),
            plan.Items.Count(i => i.Action == OperationItemAction.Skip),
            plan.Items.Count(i => i.Renamed),
            plan.BytesPlanned,
            issues);
    }
}

/// <summary>A stored operation with its counts.</summary>
public sealed record FileOperationRecord
{
    public required Guid Id { get; init; }

    public required FileOperationKind Kind { get; init; }

    public required FileOperationState State { get; init; }

    public ConflictPolicy Policy { get; init; }

    public string? Destination { get; init; }

    public Guid? DestinationSourceId { get; init; }

    public int ItemCount { get; init; }

    public long BytesPlanned { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? ApprovedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public Guid? JobId { get; init; }

    public bool RollbackRequested { get; init; }

    public OperationCounts Counts { get; init; } = OperationCounts.Empty;

    /// <summary>Phase 20 undo: the operation this one reverses.</summary>
    public Guid? ReversesOperationId { get; init; }

    /// <summary>Phase 20 undo: kind of the reversed operation (Undo means this one is a redo).</summary>
    public FileOperationKind? ReversesKind { get; init; }

    /// <summary>Phase 20: the live (planned, approved or finished) undo of this operation, if any. An operation is undone at most once.</summary>
    public Guid? ReversedById { get; init; }

    public FileOperationState? ReversedByState { get; init; }

    /// <summary>Phase 20: rows that ran and have a tested reversal path (<see cref="OperationCommands.IsReversible"/>).</summary>
    public int ReversibleRows { get; init; }

    /// <summary>Phase 20: rows that changed the disk without a reversal path (shown as "cannot be undone").</summary>
    public int IrreversibleRows { get; init; }
}

/// <summary>A journal row: the plan plus what happened.</summary>
public sealed record OperationItemRecord : PlannedItem
{
    public OperationItemStep Step { get; init; }

    public string? ContentHash { get; init; }

    public string? DestinationFileId { get; init; }

    public OperationItemOutcome Outcome { get; init; }

    public OperationIssue OutcomeIssue { get; init; }

    public string? Detail { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }
}

/// <summary>The catalog change that goes with a row's final step, applied in the same transaction.</summary>
public abstract record CatalogReconciliation;

/// <summary>A moved file: the location keeps its id (and so the item, tags, collections, favorites) and gets the new path.</summary>
public sealed record MoveLocation(Guid LocationId, string ExpectedOldPath, string NewPath, Guid NewSourceId, NewFileFacts Facts) : CatalogReconciliation
{
    /// <summary>
    /// Phase 20 rename and undo: when the item's display name is still the old file name (the user never gave it another one), it
    /// becomes the new file name. A display name the user chose is never changed by a file rename.
    /// </summary>
    public bool FollowFileName { get; init; }
}

/// <summary>A copied file inside a registered folder: a further location of the same item (never a second item).</summary>
public sealed record AddLocation(Guid ItemId, string Path, Guid SourceId, NewFileFacts Facts) : CatalogReconciliation;

/// <summary>A copy sent to the Recycle Bin: the location becomes Deleted; an item without another copy goes to ArchiveX Trash.</summary>
public sealed record RecycledLocation(Guid LocationId) : CatalogReconciliation;

/// <summary>
/// What ArchiveX knows about a file it just wrote or moved. <see cref="ContentHash"/> is null for a rename (the bytes were not read;
/// a stored hash stays valid because a rename changes neither size nor write time).
/// </summary>
public sealed record NewFileFacts(long SizeBytes, DateTimeOffset LastWriteUtc, string? ContentHash, string? FileId, long? VolumeSerial);

/// <summary>Durable plans and journals (SQLite). Every change is a short conditional transaction; none is held during file I/O.</summary>
public interface IFileOperationStore
{
    Task<IReadOnlyList<OperationCandidate>> LoadCandidatesAsync(IReadOnlyList<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationSourceInfo>> ListSourcesAsync(CancellationToken cancellationToken = default);

    Task<string> GetVaultRootAsync(CancellationToken cancellationToken = default);

    /// <summary>ADR-165: what a registered folder leaves out.</summary>
    Task<ArchiveX.Application.Sources.ExclusionSettings> GetExclusionSettingsAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>The subset of <paramref name="pathKeys"/> already catalogued as a referenced location.</summary>
    Task<IReadOnlySet<string>> FindCataloguedPathKeysAsync(IReadOnlyCollection<string> pathKeys, CancellationToken cancellationToken = default);

    /// <summary>Physical copies of <paramref name="hash"/> (managed blobs and referenced files with a current hash), excluding some locations.</summary>
    Task<IReadOnlyList<SurvivorCopy>> FindSurvivorsAsync(string hash, IReadOnlyCollection<Guid> excludedLocations, CancellationToken cancellationToken = default);

    Task SavePlanAsync(FileOperationPlan plan, CancellationToken cancellationToken = default);

    Task<FileOperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileOperationRecord>> ListAsync(int limit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationItemRecord>> GetItemsAsync(Guid id, int afterSeq, int limit, bool unfinishedOnly = false, CancellationToken cancellationToken = default);

    /// <summary>Planned → Approved. False when the plan is not (or no longer) Planned.</summary>
    Task<bool> ApproveAsync(Guid id, CancellationToken cancellationToken = default);

    Task SetJobAsync(Guid id, Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>Planned → Discarded (rows deleted). An approved plan cannot be discarded.</summary>
    Task<bool> DiscardAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Marks an approved, unfinished operation for roll-back; the job then compensates instead of continuing.</summary>
    Task<bool> RequestRollbackAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Moves a row from one step to the next (conditional on <paramref name="from"/>), with the facts that step records.</summary>
    Task<bool> AdvanceAsync(Guid id, int seq, OperationItemStep from, OperationItemStep toStep, string? contentHash = null, string? destinationFileId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives a row its final outcome and applies <paramref name="catalog"/> in the same transaction (conditional on <paramref name="from"/>).
    /// Returns the outcome actually recorded: a catalog change that conflicts with the catalog's current state is not forced; the row is
    /// then recorded as Blocked (<see cref="OperationIssue.CatalogConflict"/>) and the file stays where the disk has it.
    /// </summary>
    Task<OperationItemOutcome?> FinishItemAsync(Guid id, int seq, OperationItemStep from, OperationItemOutcome outcome, OperationIssue issue, string? detail,
        CatalogReconciliation? catalog, CancellationToken cancellationToken = default);

    /// <summary>Several <see cref="AdvanceAsync"/> calls in one transaction (group commit); returns how many rows moved.</summary>
    Task<int> AdvanceManyAsync(Guid id, IReadOnlyList<StepChange> changes, CancellationToken cancellationToken = default);

    /// <summary>Several <see cref="FinishItemAsync"/> calls in one transaction (group commit), each with its own catalog change.</summary>
    Task<IReadOnlyList<OperationItemOutcome?>> FinishManyAsync(Guid id, IReadOnlyList<RowFinish> finishes, CancellationToken cancellationToken = default);

    Task<OperationCounts> CountAsync(Guid id, CancellationToken cancellationToken = default);

    // Phase 20 (rename, undo).

    /// <summary>Catalogued referenced locations in the given folders (by registered folder and folder path): related files of a rename.</summary>
    Task<IReadOnlyList<FolderEntry>> ListFolderEntriesAsync(IReadOnlyCollection<(Guid SourceId, string Folder)> folders, CancellationToken cancellationToken = default);

    /// <summary>Media facts the naming tokens use (capture date, pixel size), for items whose media analysis succeeded.</summary>
    Task<IReadOnlyDictionary<Guid, RenameMediaFacts>> LoadRenameFactsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    /// <summary>The path each location has in the catalog now (referenced locations only; absent ids were removed).</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetLocationPathsAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default);

    /// <summary>Removes an unapproved undo plan of <paramref name="operationId"/> (one left open by a closed preview), so a new one can be made.</summary>
    Task DiscardPlannedReversalAsync(Guid operationId, CancellationToken cancellationToken = default);

    /// <summary>Approved → Finished with counts, and one activity row describing the result.</summary>
    Task<bool> FinishOperationAsync(Guid id, OperationCounts counts, bool rolledBack, CancellationToken cancellationToken = default);
}

/// <summary>A catalogued file in a folder (related-file detection).</summary>
public sealed record FolderEntry(Guid ItemId, Guid LocationId, string Path);

/// <summary>Media facts for naming tokens. Capture date is local wall-clock time as the camera recorded it.</summary>
public sealed record RenameMediaFacts(DateTime? TakenLocal, int? Width, int? Height);

/// <summary>One journal step change of a group commit.</summary>
public sealed record StepChange(int Seq, OperationItemStep From, OperationItemStep To, string? ContentHash = null, string? DestinationFileId = null);

/// <summary>One final outcome of a group commit, with the catalog change that goes with it.</summary>
public sealed record RowFinish(int Seq, OperationItemStep From, OperationItemOutcome Outcome, OperationIssue Issue, string? Detail = null, CatalogReconciliation? Catalog = null);

/// <summary>Facts about one path, read by handle without following links or recalling cloud files.</summary>
public readonly record struct FileFacts(bool Exists, bool IsDirectory, bool IsReparsePoint, bool IsLink, long Size, DateTimeOffset LastWriteUtc, string? FileId, long? VolumeSerial)
{
    public static FileFacts Absent => default;

    /// <summary>A regular file with data on this PC (not a folder, link, cloud placeholder or other reparse point).</summary>
    public bool IsRegularFile => Exists && !IsDirectory && !IsReparsePoint;
}

/// <summary>The volume a path is on.</summary>
public sealed record VolumeFacts(string VolumePath, long? Serial, bool IsNetwork, bool IsFixed, bool IsReadOnly, long? FreeBytes);

/// <summary>What the Recycle Bin call did.</summary>
public enum RecycleResult
{
    /// <summary>The file is in the Recycle Bin.</summary>
    Recycled = 0,

    /// <summary>Windows asked whether to delete the file permanently (too large for the Recycle Bin) and the answer was no.</summary>
    Declined = 1,

    /// <summary>This path cannot be recycled (no Recycle Bin for the drive, path too long for the shell): nothing was done.</summary>
    Unavailable = 2,

    /// <summary>
    /// Check #2 final re-audit (RA-06): Windows reported success, but the file is not in the Recycle Bin (it was deleted permanently by
    /// a setting ArchiveX could not see, or the Recycle Bin could not be checked). ArchiveX only recycles a file whose content is proven
    /// elsewhere (a verified copy, or the duplicate kept), so the content is not lost; the outcome says what happened.
    /// </summary>
    NotFoundInRecycleBin = 3,
}

/// <summary>
/// The file-system primitives file operations use. Windows implementation in ArchiveX.Storage; tests wrap it to inject faults.
/// There is intentionally no overwrite, no recursive delete and no permanent delete of a file ArchiveX did not create.
/// </summary>
public interface IFileOperationFileSystem
{
    FileFacts Probe(string path);

    VolumeFacts? GetVolume(string path);

    /// <summary>True when <see cref="Recycle"/> can put this path in a Recycle Bin (local fixed drive, shell path length).</summary>
    bool CanRecycle(string path);

    /// <summary>Opens the source read-only; other programs may read but not write it while ArchiveX copies.</summary>
    Stream OpenSource(string path);

    /// <summary>Creates a new staging file (fails if the name exists), pre-allocated to <paramref name="size"/>.</summary>
    Stream CreateStaging(string path, long size);

    /// <summary>
    /// Renames a regular file on its volume through its own handle, failing when <paramref name="destination"/> exists, the file is on another
    /// volume than <paramref name="destination"/>, it is a link, or (when given) its file id differs from <paramref name="expectedFileId"/>. Never copies.
    /// </summary>
    void MoveNoReplace(string source, string destination, string? expectedFileId);

    RecycleResult Recycle(string path);

    /// <summary>
    /// Deletes a regular file ArchiveX created (a staging file, or its own copy during a roll-back), through the file's handle. A link
    /// or a file whose id differs from <paramref name="expectedFileId"/> is refused (false). False when nothing exists.
    /// </summary>
    bool DeleteOwnFile(string path, string? expectedFileId);
}

/// <summary>Use cases for the UI.</summary>
public interface IFileOperationService
{
    /// <summary>Validates and plans the request, and stores the plan (Planned). Nothing on disk changes.</summary>
    Task<FileOperationPlan> PlanAsync(FileOperationRequest request, CancellationToken cancellationToken = default);

    /// <summary>Approves exactly the stored rows and queues the job. Returns the job id.</summary>
    Task<Guid> ApproveAsync(Guid operationId, CancellationToken cancellationToken = default);

    Task<bool> DiscardAsync(Guid operationId, CancellationToken cancellationToken = default);

    /// <summary>Asks the job to undo what can be undone safely (see ADR-146) and queues it.</summary>
    Task<bool> RollBackAsync(Guid operationId, CancellationToken cancellationToken = default);

    /// <summary>Resumes an interrupted, paused, failed or cancelled operation from its journal.</summary>
    Task<bool> ResumeAsync(Guid operationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileOperationRecord>> ListAsync(int limit = 100, CancellationToken cancellationToken = default);

    Task<FileOperationRecord?> GetAsync(Guid operationId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OperationItemRecord>> GetItemsAsync(Guid operationId, int afterSeq = -1, int limit = 500, CancellationToken cancellationToken = default);
}

/// <summary>Raised when SQLite refuses a second live undo of the same operation (unique index, schema 13).</summary>
public sealed class DuplicateReversalException : Exception
{
    public DuplicateReversalException()
        : base("This operation already has an undo.")
    {
    }

    public DuplicateReversalException(string message)
        : base(message)
    {
    }

    public DuplicateReversalException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The plan cannot be made at all (destination unusable). Row-level problems never throw; they are rows with an issue.</summary>
public sealed class FileOperationPlanException : Exception
{
    public FileOperationPlanException(PlanProblem problem, string message)
        : base(message) => Problem = problem;

    public FileOperationPlanException()
    {
    }

    public FileOperationPlanException(string message)
        : base(message)
    {
    }

    public FileOperationPlanException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PlanProblem Problem { get; }

    /// <summary>Phase 20: for <see cref="PlanProblem.TemplateInvalid"/>, what is wrong with the naming template.</summary>
    public TemplateProblem Template { get; init; }
}

/// <summary>Why a whole request was refused.</summary>
public enum PlanProblem
{
    None = 0,
    NoTargets,
    TooManyTargets,
    DestinationRequired,
    DestinationInvalid,
    DestinationMissing,
    DestinationIsLink,
    DestinationInsideLibraryData,
    DestinationNotInSource,
    DestinationSourceUnavailable,
    DestinationReadOnly,
    UnexpectedDestination,

    // Phase 20.
    RenameSpecRequired,
    TemplateInvalid,
    OperationNotFound,
    OperationNotFinished,
    NotUndoable,
    AlreadyUndone,

    /// <summary>ADR-165: a system folder, or a folder excluded from the library.</summary>
    DestinationProtected,
}

/// <summary>Limits and test seams.</summary>
public sealed class FileOperationOptions
{
    /// <summary>Free space kept on a destination volume beyond the planned bytes.</summary>
    public long FreeSpaceMargin { get; init; } = 64L * 1024 * 1024;

    public int MaxTargets { get; init; } = 100_000;

    /// <summary>Test seam: treat every move as cross-volume (copy → verify → Recycle Bin) so that path runs on one test volume.</summary>
    public bool ForceCrossVolume { get; init; }
}
