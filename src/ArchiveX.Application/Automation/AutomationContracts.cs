using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Search;

namespace ArchiveX.Application.Automation;

/// <summary>A stored rule. <see cref="Rule"/> is null when its stored definition cannot be read; <see cref="Error"/> says why.</summary>
public sealed record StoredAutomationRule(Guid Id, string Name, bool IsEnabled, int Order, int Version, AutomationRule? Rule, string? Error)
{
    public bool IsValid => Rule is not null && Error is null;
}

/// <summary>Which items a run looks at: the whole catalog, the items of one folder (after its scan) or of one import.</summary>
public sealed record AutomationScope(Guid? SourceId = null, Guid? ImportJobId = null)
{
    public static AutomationScope All { get; } = new();
}

/// <summary>A rule as a run used it (name and version frozen when the run started).</summary>
public sealed record AutomationRuleRef(Guid Id, string Name, int Version);

public sealed record NewAutomationRun(AutomationRunMode Mode, AutomationTriggerKind Trigger, IReadOnlyList<AutomationRule> Rules)
{
    public AutomationScope Scope { get; init; } = AutomationScope.All;

    /// <summary>Durable identity of the event that started the run ("scan:{job}", "import:{job}"): one run per event, ever.</summary>
    public string? TriggerKey { get; init; }

    public Guid? TriggerJobId { get; init; }

    /// <summary>The dry run this real run was started from (its results are compared after the run).</summary>
    public Guid? PreviewRunId { get; init; }
}

/// <summary>A run record (<c>AutomationRuns</c>): counts only, never file paths or contents.</summary>
public sealed record AutomationRun
{
    public required Guid Id { get; init; }

    public AutomationRunMode Mode { get; init; }

    public AutomationTriggerKind Trigger { get; init; }

    public Guid? TriggerJobId { get; init; }

    public AutomationScope Scope { get; init; } = AutomationScope.All;

    public AutomationRunState State { get; init; }

    public IReadOnlyList<AutomationRuleRef> Rules { get; init; } = [];

    public Guid? Cursor { get; init; }

    public long ItemsMatched { get; init; }

    /// <summary>Dry run: changes planned. Real run: changes applied.</summary>
    public long Changes { get; init; }

    /// <summary>Real run: planned changes not made because the value changed between planning and applying.</summary>
    public long Stale { get; init; }

    public long Satisfied { get; init; }

    public long Duplicates { get; init; }

    public long InvalidTargets { get; init; }

    public long Conflicts { get; init; }

    public string? Error { get; init; }

    public AutomationRevertState RevertState { get; init; }

    public long Reverted { get; init; }

    public long KeptChanged { get; init; }

    public long KeptGone { get; init; }

    public Guid? PreviewRunId { get; init; }

    /// <summary>Set after a real run started from a dry run: whether it made exactly the planned changes.</summary>
    public bool? MatchesPreview { get; init; }

    public Guid? JobId { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? StartedUtc { get; init; }

    public DateTimeOffset? FinishedUtc { get; init; }

    public DateTimeOffset? RevertedUtc { get; init; }

    public bool IsFinished => State is AutomationRunState.Completed or AutomationRunState.Cancelled or AutomationRunState.Failed;

    /// <summary>A real run that finished (or stopped) with changes that are not all undone yet.</summary>
    public bool CanRevert => Mode == AutomationRunMode.Apply && IsFinished && Changes > 0
        && RevertState is AutomationRevertState.None or AutomationRevertState.Reverting;
}

/// <summary>One journal entry, with the current names of its item and target (null when they are gone).</summary>
public sealed record AutomationChangeRecord(
    long Seq,
    Guid ItemId,
    string? ItemName,
    Guid RuleId,
    AutomationActionKind Kind,
    Guid? TargetId,
    string? TargetName,
    bool Before,
    bool After,
    AutomationChangeState State);

public sealed record AutomationConflictRecord(
    long Seq,
    Guid ItemId,
    string? ItemName,
    AutomationSlotKind Slot,
    Guid? TargetId,
    string? TargetName,
    Guid WinnerRuleId,
    AutomationActionKind WinnerKind,
    Guid LoserRuleId,
    AutomationActionKind LoserKind);

public sealed record AutomationPage<T>(IReadOnlyList<T> Items, long? NextAfterSeq);

/// <summary>Input of one planning read.</summary>
public sealed record AutomationBatchRequest(
    IReadOnlyList<SearchExpression> Conditions,
    AutomationScope Scope,
    Guid? After,
    int Limit,
    IReadOnlyCollection<Guid> TagTargets,
    IReadOnlyCollection<Guid> CollectionTargets,
    DateTimeOffset Now);

/// <summary>
/// One planning read, done in a single read transaction (a consistent snapshot): the items with ids in
/// (<see cref="AutomationBatchRequest.After"/>, <see cref="Horizon"/>] matching any condition, in ascending id order, their current
/// values for the run's targets, and which targets exist. <see cref="Horizon"/> null means every remaining id was covered.
/// </summary>
public sealed record AutomationBatch(IReadOnlyList<ItemMatch> Items, Guid? Horizon, IReadOnlySet<Guid> ValidTags, IReadOnlySet<Guid> ValidCollections)
{
    public bool IsLast => Horizon is null;

    public bool IsValidTarget(AutomationSlotKind slot, Guid id) => slot switch
    {
        AutomationSlotKind.Tag => ValidTags.Contains(id),
        AutomationSlotKind.Collection => ValidCollections.Contains(id),
        _ => true,
    };
}

public sealed record BatchCommitResult(int Applied, int Stale);

public sealed record RevertBatchResult(int Processed, int Reverted, int KeptChanged, int KeptGone);

/// <summary>A completed scan or import that has not had its triggered run yet (start-up catch-up).</summary>
public sealed record PendingTrigger(Guid JobId, AutomationTriggerKind Kind, Guid? SourceId, DateTimeOffset FinishedUtc);

/// <summary>
/// Persistence of rules, runs, the change journal and schedules. The only catalog writes it offers are the six metadata actions
/// of <see cref="AutomationActionKind"/> and their exact undo, each applied together with its journal row in one transaction
/// (ADR-115). It has no operation that touches a file, a path, a folder registration or the vault, and takes no SQL text.
/// </summary>
public interface IAutomationStore
{
    // ------------------------------------------------------------------ rules

    Task<IReadOnlyList<StoredAutomationRule>> ListRulesAsync(CancellationToken cancellationToken = default);

    Task<StoredAutomationRule?> GetRuleAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Inserts the rule (version 1) or replaces it when <paramref name="expectedVersion"/> matches (version + 1).</summary>
    /// <exception cref="Catalog.CatalogConflictException">The rule was changed meanwhile, or the rule limit is reached.</exception>
    Task<AutomationRule> SaveRuleAsync(AutomationRule rule, int? expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>Deletes the rule. Runs keep their frozen copy, so their history and undo stay available.</summary>
    Task<bool> DeleteRuleAsync(Guid id, CancellationToken cancellationToken = default);

    Task SetRuleEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Sets <see cref="AutomationRule.Order"/> to the position in <paramref name="orderedIds"/> (unknown ids are ignored).</summary>
    Task ReorderRulesAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------ runs

    /// <summary>Creates a run; with a trigger key that already has a run, returns that run instead (Created = false).</summary>
    Task<(AutomationRun Run, bool Created)> CreateRunAsync(NewAutomationRun run, CancellationToken cancellationToken = default);

    Task<AutomationRun?> GetRunAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Newest first; keyset by creation (<paramref name="before"/> = the last run of the previous page).</summary>
    Task<IReadOnlyList<AutomationRun>> ListRunsAsync(int limit, Guid? before = null, CancellationToken cancellationToken = default);

    /// <summary>The frozen rule definitions of a run, in precedence order.</summary>
    Task<IReadOnlyList<AutomationRule>> GetRunRulesAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<bool> StartRunAsync(Guid runId, Guid jobId, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task SetRunStateAsync(Guid runId, AutomationRunState state, string? reason, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Records whether a real run made exactly the changes of the dry run it was started from.</summary>
    Task SetPreviewComparisonAsync(Guid runId, bool matches, CancellationToken cancellationToken = default);

    /// <summary>Runs left Pending, Running or Interrupted (start-up reconciliation).</summary>
    Task<IReadOnlyList<AutomationRun>> ListOpenRunsAsync(CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------ planning and applying

    Task<AutomationBatch> ReadBatchAsync(AutomationBatchRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// One transaction: records the batch (dry run: planned rows; real run: each change applied only if the value is still the
    /// planned "before", else recorded as stale), its conflicts and counts, and moves the run's cursor to <paramref name="cursor"/>.
    /// A batch whose cursor the run has already passed is ignored (a resumed run never applies anything twice).
    /// </summary>
    Task<BatchCommitResult> CommitBatchAsync(Guid runId, Guid? previousCursor, Guid? cursor, PlannedBatch batch, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task<AutomationPage<AutomationChangeRecord>> ListChangesAsync(Guid runId, long? afterSeq, int limit, CancellationToken cancellationToken = default);

    Task<AutomationPage<AutomationConflictRecord>> ListConflictsAsync(Guid runId, long? afterSeq, int limit, CancellationToken cancellationToken = default);

    /// <summary>Planned/applied change counts by action kind (for the preview summary).</summary>
    Task<IReadOnlyDictionary<AutomationActionKind, long>> CountChangesByKindAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>True when the real run's applied changes equal the dry run's planned changes (item, action, target, values, rule).</summary>
    Task<bool> SameChangesAsync(Guid previewRunId, Guid applyRunId, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------ undo

    Task<bool> BeginRevertAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>One transaction: undoes up to <paramref name="limit"/> applied changes, newest first, never overwriting a newer value.</summary>
    Task<RevertBatchResult> RevertBatchAsync(Guid runId, int limit, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task<AutomationRun?> CompleteRevertAsync(Guid runId, DateTimeOffset now, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------ triggers, watcher setting

    /// <summary>Completed scans and imports finished after <paramref name="sinceUtc"/> that have no triggered run yet.</summary>
    Task<IReadOnlyList<PendingTrigger>> ListPendingTriggersAsync(DateTimeOffset sinceUtc, int limit, CancellationToken cancellationToken = default);

    Task<bool> IsWatchingEnabledAsync(CancellationToken cancellationToken = default);

    Task SetWatchingEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------------ schedules

    Task<IReadOnlyList<ScanSchedule>> ListSchedulesAsync(CancellationToken cancellationToken = default);

    /// <exception cref="Catalog.CatalogConflictException">The schedule limit is reached.</exception>
    Task SaveScheduleAsync(ScanSchedule schedule, CancellationToken cancellationToken = default);

    Task<bool> DeleteScheduleAsync(Guid id, CancellationToken cancellationToken = default);

    Task MarkScheduleRunAsync(Guid id, DateTimeOffset runUtc, string result, CancellationToken cancellationToken = default);
}

/// <summary>Job payloads of the automation kinds.</summary>
public sealed record AutomationRunPayload(Guid RunId);

public sealed record AutomationRevertPayload(Guid RunId);

public static class AutomationJobs
{
    /// <summary>Every automation job holds this lock: runs and undos never overlap, so their journals stay ordered.</summary>
    public const string Lock = "automation";

    public const string ManualDedupKey = "automation:manual";

    public static string RunDedupKey(Guid runId) => "automation:run:" + runId.ToString("D");

    public static string RevertDedupKey(Guid runId) => "automation:revert:" + runId.ToString("D");

    public static string TriggerKey(AutomationTriggerKind kind, Guid jobId) =>
        (kind == AutomationTriggerKind.Scan ? "scan:" : "import:") + jobId.ToString("D");
}
