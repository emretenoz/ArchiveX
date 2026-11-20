namespace ArchiveX.Domain.Automation;

/// <summary>
/// The catalog facts of one item that the rules of a run can change: whether it has each target tag, whether it is a member
/// of each target collection, and whether it is a favorite. Only targets named by the run's rules are included.
/// </summary>
public sealed record AutomationItemState(Guid ItemId, bool IsFavorite, IReadOnlySet<Guid> Tags, IReadOnlySet<Guid> Collections)
{
    public bool Has(AutomationSlotKind slot, Guid? target) => slot switch
    {
        AutomationSlotKind.Tag => target is { } t && Tags.Contains(t),
        AutomationSlotKind.Collection => target is { } c && Collections.Contains(c),
        _ => IsFavorite,
    };
}

/// <summary>One change the run makes (real run) or would make (dry run). <see cref="Before"/>/<see cref="After"/> are the slot values.</summary>
public sealed record PlannedChange(Guid ItemId, Guid RuleId, int ActionIndex, AutomationActionKind Kind, Guid? TargetId, bool Before, bool After);

/// <summary>Two rules wanted opposite values for the same slot of the same item; the winner's action is the one planned.</summary>
public sealed record PlannedConflict(Guid ItemId, AutomationSlotKind Slot, Guid? TargetId, Guid WinnerRuleId, AutomationActionKind WinnerKind, Guid LoserRuleId, AutomationActionKind LoserKind);

/// <summary>Counts of a planned item batch (beside the changes and conflicts themselves).</summary>
public sealed record PlanCounts(long Matched, long Satisfied, long Duplicates, long InvalidTargets)
{
    public static PlanCounts Zero { get; } = new(0, 0, 0, 0);

    public PlanCounts Add(PlanCounts other) =>
        new(Matched + other.Matched, Satisfied + other.Satisfied, Duplicates + other.Duplicates, InvalidTargets + other.InvalidTargets);
}

/// <summary>The plan for one batch of items, in a fixed order (item id, then rule precedence, then action order).</summary>
public sealed record PlannedBatch(IReadOnlyList<PlannedChange> Changes, IReadOnlyList<PlannedConflict> Conflicts, PlanCounts Counts);

/// <summary>An item and the rules (indexes into the run's precedence-ordered rule list) whose condition it matches.</summary>
public sealed record ItemMatch(AutomationItemState State, IReadOnlyList<int> RuleIndexes);

/// <summary>
/// Pure, deterministic conflict resolution and diffing (ADR-113). Every condition of a run is evaluated against the catalog as
/// it was before the run touched the item, so the outcome does not depend on which rule "ran first": precedence only decides
/// who wins when two rules want opposite values for the same slot.
/// <list type="number">
/// <item>Rules are taken in precedence order (<see cref="AutomationRule.ComparePrecedence"/>), actions in their stored order.</item>
/// <item>The first rule that claims a slot (tag T, collection C, favorite) of an item decides its value.</item>
/// <item>A later rule that wants the same value is a duplicate (counted, not a conflict); one that wants the opposite value is a
/// conflict (recorded with both rules and actions; the earlier rule won because of its precedence).</item>
/// <item>An action whose tag or collection is gone or is a smart collection is an invalid target (counted, never applied).</item>
/// <item>A winning value equal to the current one is "already satisfied" (counted, no change, nothing to undo).</item>
/// </list>
/// Dry run and real run call this same function on the same facts (ADR-114).
/// </summary>
public static class AutomationPlanner
{
    /// <param name="rules">The run's rules, already in precedence order.</param>
    /// <param name="items">Matched items in ascending id order with the indexes of the rules they match.</param>
    /// <param name="validTargets">Tags and manual collections that exist (a smart collection is never valid).</param>
    public static PlannedBatch Plan(IReadOnlyList<AutomationRule> rules, IReadOnlyList<ItemMatch> items, Func<AutomationSlotKind, Guid, bool> validTargets)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(validTargets);
        var changes = new List<PlannedChange>();
        var conflicts = new List<PlannedConflict>();
        long satisfied = 0, duplicates = 0, invalid = 0;
        var claims = new Dictionary<(AutomationSlotKind, Guid?), (int Rule, int Action, bool Desired)>();
        var order = new List<(AutomationSlotKind Slot, Guid? Target)>();
        foreach (var match in items)
        {
            claims.Clear();
            order.Clear();
            foreach (var ruleIndex in match.RuleIndexes.Order())
            {
                var rule = rules[ruleIndex];
                for (var a = 0; a < rule.Actions.Count; a++)
                {
                    var action = rule.Actions[a];
                    if (action.Slot != AutomationSlotKind.Favorite && !validTargets(action.Slot, action.TargetId!.Value))
                    {
                        invalid++;
                        continue;
                    }

                    var key = (action.Slot, action.TargetId);
                    if (claims.TryGetValue(key, out var winner))
                    {
                        if (winner.Desired == action.Desired)
                        {
                            duplicates++;
                        }
                        else
                        {
                            var w = rules[winner.Rule];
                            conflicts.Add(new PlannedConflict(match.State.ItemId, action.Slot, action.TargetId, w.Id, w.Actions[winner.Action].Kind, rule.Id, action.Kind));
                        }

                        continue;
                    }

                    claims[key] = (ruleIndex, a, action.Desired);
                    order.Add(key);
                }
            }

            foreach (var key in order)
            {
                var claim = claims[key];
                var current = match.State.Has(key.Item1, key.Item2);
                if (current == claim.Desired)
                {
                    satisfied++;
                    continue;
                }

                var rule = rules[claim.Rule];
                changes.Add(new PlannedChange(match.State.ItemId, rule.Id, claim.Action, rule.Actions[claim.Action].Kind, key.Item2, current, claim.Desired));
            }
        }

        return new PlannedBatch(changes, conflicts, new PlanCounts(items.Count, satisfied, duplicates, invalid));
    }
}
