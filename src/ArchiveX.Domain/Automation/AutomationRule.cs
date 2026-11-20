using System.Globalization;
using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Automation;

/// <summary>
/// What a rule action does. Every kind changes one catalog relation or flag of one item and can be undone exactly
/// (ADR-112). There is deliberately no kind that touches a file, a path, a source, the vault or anything outside the catalog.
/// Values are persisted (rule definitions, run journals) and pinned by tests.
/// </summary>
public enum AutomationActionKind
{
    AddTag = 1,
    RemoveTag = 2,
    AddToCollection = 3,
    RemoveFromCollection = 4,
    SetFavorite = 5,
    ClearFavorite = 6,
}

/// <summary>Which catalog fact an action changes (two actions on the same slot of one item can conflict).</summary>
public enum AutomationSlotKind
{
    Tag = 0,
    Collection = 1,
    Favorite = 2,
}

/// <summary>When a rule runs on its own. A rule can always be run by hand. Values are persisted (flags).</summary>
[Flags]
public enum AutomationTriggers
{
    None = 0,

    /// <summary>After a managed import completed: the items that import added.</summary>
    AfterImport = 1,

    /// <summary>After a referenced folder scan completed: the items of that folder.</summary>
    AfterScan = 2,
}

/// <summary>What started a run. Values are persisted.</summary>
public enum AutomationTriggerKind
{
    Manual = 0,
    Import = 1,
    Scan = 2,
}

/// <summary>A dry run (nothing changes) or a real run. Both use the same planner (ADR-114). Values are persisted.</summary>
public enum AutomationRunMode
{
    Preview = 0,
    Apply = 1,
}

/// <summary>Lifecycle of a run record. Values are persisted.</summary>
public enum AutomationRunState
{
    Pending = 0,
    Running = 1,
    Completed = 2,
    Cancelled = 3,
    Failed = 4,

    /// <summary>ArchiveX stopped while the run was going; committed batches stand, the run continues from its cursor.</summary>
    Interrupted = 5,
}

/// <summary>Undo state of a real run. Values are persisted.</summary>
public enum AutomationRevertState
{
    None = 0,
    Reverting = 1,

    /// <summary>Every applied change was undone.</summary>
    Reverted = 2,

    /// <summary>Undo finished, but some changes were kept because the item changed since, or the item or target is gone.</summary>
    Partial = 3,
}

/// <summary>State of one journal entry. Values are persisted.</summary>
public enum AutomationChangeState
{
    /// <summary>Dry run: this change would be made.</summary>
    Planned = 0,

    /// <summary>Real run: the change was made (in the same transaction as this row).</summary>
    Applied = 1,

    /// <summary>Undone: the previous value is back.</summary>
    Reverted = 2,

    /// <summary>Not undone: the value was changed again after the run (by the user or another run), so it was left alone.</summary>
    KeptChanged = 3,

    /// <summary>Not undone: the item, tag or collection no longer exists (or the item is in Trash and was purged).</summary>
    KeptGone = 4,

    /// <summary>Real run: not made, because the value changed between planning and applying (nothing was written).</summary>
    Stale = 5,
}

/// <summary>One metadata action of a rule. <see cref="TargetId"/> is the tag or collection; favorites have none.</summary>
public sealed record AutomationAction(AutomationActionKind Kind, Guid? TargetId = null)
{
    /// <summary>Name of the target when the rule was saved (display only; the id is authoritative).</summary>
    public string? TargetName { get; init; }

    public AutomationSlotKind Slot => SlotOf(Kind);

    /// <summary>The value the slot has after the action: tag present, member of the collection, favorite.</summary>
    public bool Desired => DesiredOf(Kind);

    public static AutomationSlotKind SlotOf(AutomationActionKind kind) => kind switch
    {
        AutomationActionKind.AddTag or AutomationActionKind.RemoveTag => AutomationSlotKind.Tag,
        AutomationActionKind.AddToCollection or AutomationActionKind.RemoveFromCollection => AutomationSlotKind.Collection,
        AutomationActionKind.SetFavorite or AutomationActionKind.ClearFavorite => AutomationSlotKind.Favorite,
        _ => throw new ArgumentException("Unknown automation action kind."),
    };

    public static bool DesiredOf(AutomationActionKind kind) =>
        kind is AutomationActionKind.AddTag or AutomationActionKind.AddToCollection or AutomationActionKind.SetFavorite;

    public static AutomationActionKind KindOf(AutomationSlotKind slot, bool desired) => (slot, desired) switch
    {
        (AutomationSlotKind.Tag, true) => AutomationActionKind.AddTag,
        (AutomationSlotKind.Tag, false) => AutomationActionKind.RemoveTag,
        (AutomationSlotKind.Collection, true) => AutomationActionKind.AddToCollection,
        (AutomationSlotKind.Collection, false) => AutomationActionKind.RemoveFromCollection,
        (AutomationSlotKind.Favorite, true) => AutomationActionKind.SetFavorite,
        _ => AutomationActionKind.ClearFavorite,
    };
}

/// <summary>
/// A user-defined rule: "items matching <see cref="Condition"/> get <see cref="Actions"/>". The condition is a Phase 12
/// <see cref="SearchExpression"/> (the same model, syntax and SQL compiler as search and smart collections), never code.
/// Rules start disabled; <see cref="Order"/> (then <see cref="Id"/>) decides precedence (ADR-113).
/// </summary>
public sealed record AutomationRule
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 1000;
    public const int MaxActions = 8;
    public const int MaxRules = 200;

    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>False by default: a new rule never runs by itself until the user enables it.</summary>
    public bool IsEnabled { get; init; }

    /// <summary>Precedence: lower runs first and wins conflicts; ties are broken by <see cref="Id"/> (creation order).</summary>
    public int Order { get; init; }

    public AutomationTriggers Triggers { get; init; }

    public required SearchExpression Condition { get; init; }

    public required IReadOnlyList<AutomationAction> Actions { get; init; }

    /// <summary>Incremented on every edit; runs record the version they used.</summary>
    public int Version { get; init; } = 1;

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset ModifiedUtc { get; init; }

    /// <summary>When the rule was last enabled; triggered runs only use rules enabled before their event (no retroactive runs).</summary>
    public DateTimeOffset? EnabledUtc { get; init; }

    /// <summary>Deterministic precedence: <see cref="Order"/>, then <see cref="Id"/> (ordinal on the canonical text).</summary>
    public static int ComparePrecedence(AutomationRule a, AutomationRule b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var byOrder = a.Order.CompareTo(b.Order);
        return byOrder != 0 ? byOrder : string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D"));
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when the rule cannot be stored or run: name or description too long, no or too
    /// many actions, an unknown action kind, a tag/collection action without a target, a favorite action with one, the same
    /// slot set two different ways by this rule, unknown trigger flags, or an invalid condition.
    /// </summary>
    public void Validate()
    {
        if (Id == Guid.Empty)
        {
            throw new ArgumentException("A rule needs an id.");
        }

        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > MaxNameLength)
        {
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"A rule name is 1 to {MaxNameLength} characters."));
        }

        if (Description is { Length: > MaxDescriptionLength })
        {
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"A rule description is at most {MaxDescriptionLength} characters."));
        }

        if (((int)Triggers & ~(int)(AutomationTriggers.AfterImport | AutomationTriggers.AfterScan)) != 0)
        {
            throw new ArgumentException("Unknown rule trigger.");
        }

        if (Version < 1)
        {
            throw new ArgumentException("A rule version starts at 1.");
        }

        ArgumentNullException.ThrowIfNull(Condition);
        Condition.Validate();
        ValidateActions(Actions);
    }

    public static void ValidateActions(IReadOnlyList<AutomationAction>? actions)
    {
        if (actions is null || actions.Count == 0)
        {
            throw new ArgumentException("A rule needs at least one action.");
        }

        if (actions.Count > MaxActions)
        {
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"A rule has at most {MaxActions} actions."));
        }

        var slots = new Dictionary<(AutomationSlotKind, Guid?), bool>();
        foreach (var action in actions)
        {
            if (action is null || !Enum.IsDefined(action.Kind))
            {
                throw new ArgumentException("Unknown automation action.");
            }

            var needsTarget = action.Slot != AutomationSlotKind.Favorite;
            if (needsTarget && action.TargetId is not { } id || needsTarget && action.TargetId == Guid.Empty)
            {
                throw new ArgumentException("A tag or collection action needs its tag or collection.");
            }

            if (!needsTarget && action.TargetId is not null)
            {
                throw new ArgumentException("A favorite action has no target.");
            }

            if (action.TargetName is { Length: > SearchExpression.MaxTextLength })
            {
                throw new ArgumentException("The stored target name is too long.");
            }

            var key = (action.Slot, action.TargetId);
            if (slots.TryGetValue(key, out var desired))
            {
                throw new ArgumentException(desired == action.Desired
                    ? "The rule repeats an action."
                    : "The rule both sets and clears the same tag, collection or favorite.");
            }

            slots[key] = action.Desired;
        }
    }
}
