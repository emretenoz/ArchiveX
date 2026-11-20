using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Tests;

/// <summary>Phase 14: deterministic conflict resolution and diffing (ADR-113), rule validation, pinned values.</summary>
public class AutomationPlannerTests
{
    private static readonly Guid TagA = Guid.Parse("00000000-0000-7000-8000-00000000000a");
    private static readonly Guid TagB = Guid.Parse("00000000-0000-7000-8000-00000000000b");
    private static readonly Guid Coll = Guid.Parse("00000000-0000-7000-8000-0000000000c0");

    private static readonly SearchExpression Any = SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = "a" });

    private static AutomationRule Rule(string id, int order, params AutomationAction[] actions) => new()
    {
        Id = Guid.Parse(id),
        Name = "r" + order,
        Order = order,
        Condition = Any,
        Actions = actions,
    };

    private static AutomationItemState Item(int n, bool favorite = false, Guid[]? tags = null, Guid[]? collections = null) =>
        new(Guid.Parse($"00000000-0000-7000-8000-{n:D12}"), favorite, (tags ?? []).ToHashSet(), (collections ?? []).ToHashSet());

    private static bool AllValid(AutomationSlotKind slot, Guid id) => true;

    [Fact]
    public void Enum_values_are_pinned()
    {
        Assert.Equal([1, 2, 3, 4, 5, 6], Enum.GetValues<AutomationActionKind>().Select(v => (int)v));
        Assert.Equal(["AddTag", "RemoveTag", "AddToCollection", "RemoveFromCollection", "SetFavorite", "ClearFavorite"], Enum.GetNames<AutomationActionKind>());
        Assert.Equal([0, 1, 2], Enum.GetValues<AutomationTriggerKind>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4, 5], Enum.GetValues<AutomationRunState>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3, 4, 5], Enum.GetValues<AutomationChangeState>().Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3], Enum.GetValues<AutomationRevertState>().Select(v => (int)v));
        Assert.Equal([0, 1, 2], Enum.GetValues<AutomationTriggers>().Where(v => v != AutomationTriggers.None).Prepend(AutomationTriggers.None).Select(v => (int)v));
        Assert.Equal([0, 1, 2, 3], Enum.GetValues<ScanScheduleKind>().Select(v => (int)v));
    }

    [Fact]
    public void Only_metadata_actions_exist()
    {
        // Criterion 3 (no physical file modification), model level: every action kind maps to a catalog slot; nothing else exists.
        foreach (var kind in Enum.GetValues<AutomationActionKind>())
        {
            Assert.True(Enum.IsDefined(AutomationAction.SlotOf(kind)));
        }

        Assert.All(Enum.GetNames<AutomationActionKind>(), n => Assert.Matches("^(Add|Remove|Set|Clear)(Tag|ToCollection|FromCollection|Favorite)$", n));
        Assert.Throws<ArgumentException>(() => AutomationAction.SlotOf((AutomationActionKind)7));
        Assert.Throws<ArgumentException>(() => AutomationRule.ValidateActions([new AutomationAction((AutomationActionKind)99, TagA)]));
        Assert.Throws<ArgumentException>(() => AutomationRule.ValidateActions([new AutomationAction(0)]));
    }

    [Fact]
    public void Validation_rejects_invalid_rules()
    {
        var ok = Rule("00000000-0000-7000-8000-000000000001", 1, new AutomationAction(AutomationActionKind.AddTag, TagA));
        ok.Validate();
        Assert.False(ok.IsEnabled); // disabled unless the user enables it
        Assert.Throws<ArgumentException>(() => (ok with { Name = " " }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Name = new string('x', 101) }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Description = new string('x', 1001) }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = [] }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = Enumerable.Range(0, 9).Select(_ => new AutomationAction(AutomationActionKind.AddTag, Guid.NewGuid())).ToList() }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = [new AutomationAction(AutomationActionKind.AddTag)] }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = [new AutomationAction(AutomationActionKind.AddTag, Guid.Empty)] }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = [new AutomationAction(AutomationActionKind.SetFavorite, TagA)] }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = [new AutomationAction(AutomationActionKind.AddTag, TagA), new AutomationAction(AutomationActionKind.RemoveTag, TagA)] }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Actions = [new AutomationAction(AutomationActionKind.AddTag, TagA), new AutomationAction(AutomationActionKind.AddTag, TagA)] }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Triggers = (AutomationTriggers)8 }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Condition = SearchExpression.All() }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Version = 0 }).Validate());
    }

    [Fact]
    public void Earlier_rule_wins_a_conflict_and_the_conflict_is_recorded()
    {
        var add = Rule("00000000-0000-7000-8000-000000000001", 1, new AutomationAction(AutomationActionKind.AddTag, TagA));
        var remove = Rule("00000000-0000-7000-8000-000000000002", 2, new AutomationAction(AutomationActionKind.RemoveTag, TagA));
        var item = Item(1);

        var plan = AutomationPlanner.Plan([add, remove], [new ItemMatch(item, [0, 1])], AllValid);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(AutomationActionKind.AddTag, change.Kind);
        Assert.Equal(add.Id, change.RuleId);
        var conflict = Assert.Single(plan.Conflicts);
        Assert.Equal((add.Id, AutomationActionKind.AddTag, remove.Id, AutomationActionKind.RemoveTag), (conflict.WinnerRuleId, conflict.WinnerKind, conflict.LoserRuleId, conflict.LoserKind));

        // Swapping precedence swaps the winner (and the item already lacks the tag: satisfied, no change).
        var plan2 = AutomationPlanner.Plan([remove, add], [new ItemMatch(item, [0, 1])], AllValid);
        Assert.Empty(plan2.Changes);
        Assert.Equal(1, plan2.Counts.Satisfied);
        Assert.Equal(remove.Id, Assert.Single(plan2.Conflicts).WinnerRuleId);
    }

    [Fact]
    public void Precedence_ties_are_broken_by_id()
    {
        var a = Rule("00000000-0000-7000-8000-000000000001", 5, new AutomationAction(AutomationActionKind.SetFavorite));
        var b = Rule("00000000-0000-7000-8000-000000000002", 5, new AutomationAction(AutomationActionKind.ClearFavorite));
        var list = new List<AutomationRule> { b, a };
        list.Sort(AutomationRule.ComparePrecedence);
        Assert.Equal([a.Id, b.Id], list.Select(r => r.Id));
    }

    [Fact]
    public void Same_value_from_two_rules_is_a_duplicate_not_a_conflict()
    {
        var a = Rule("00000000-0000-7000-8000-000000000001", 1, new AutomationAction(AutomationActionKind.AddToCollection, Coll));
        var b = Rule("00000000-0000-7000-8000-000000000002", 2, new AutomationAction(AutomationActionKind.AddToCollection, Coll), new AutomationAction(AutomationActionKind.AddTag, TagB));

        var plan = AutomationPlanner.Plan([a, b], [new ItemMatch(Item(1), [0, 1])], AllValid);

        Assert.Equal(2, plan.Changes.Count);
        Assert.Empty(plan.Conflicts);
        Assert.Equal(1, plan.Counts.Duplicates);
        Assert.Equal(a.Id, plan.Changes[0].RuleId);
    }

    [Fact]
    public void Satisfied_and_invalid_targets_produce_no_change()
    {
        var rule = Rule("00000000-0000-7000-8000-000000000001", 1,
            new AutomationAction(AutomationActionKind.AddTag, TagA), new AutomationAction(AutomationActionKind.AddTag, TagB), new AutomationAction(AutomationActionKind.SetFavorite));
        var item = Item(1, favorite: true, tags: [TagA]);

        var plan = AutomationPlanner.Plan([rule], [new ItemMatch(item, [0])], (slot, id) => id != TagB);

        Assert.Empty(plan.Changes);
        Assert.Equal(2, plan.Counts.Satisfied);
        Assert.Equal(1, plan.Counts.InvalidTargets);
    }

    [Fact]
    public void The_plan_is_identical_for_identical_input()
    {
        var rules = new[]
        {
            Rule("00000000-0000-7000-8000-000000000001", 1, new AutomationAction(AutomationActionKind.AddTag, TagA), new AutomationAction(AutomationActionKind.ClearFavorite)),
            Rule("00000000-0000-7000-8000-000000000002", 2, new AutomationAction(AutomationActionKind.RemoveTag, TagA), new AutomationAction(AutomationActionKind.SetFavorite)),
            Rule("00000000-0000-7000-8000-000000000003", 3, new AutomationAction(AutomationActionKind.AddToCollection, Coll)),
        };
        var random = new Random(14);
        var items = Enumerable.Range(1, 200).Select(n => new ItemMatch(
            Item(n, random.Next(2) == 0, random.Next(2) == 0 ? [TagA] : null, random.Next(3) == 0 ? [Coll] : null),
            Enumerable.Range(0, 3).Where(_ => random.Next(2) == 0).ToList())).ToList();

        var first = AutomationPlanner.Plan(rules, items, AllValid);
        var second = AutomationPlanner.Plan(rules, items, AllValid);

        Assert.Equal(first.Changes, second.Changes);
        Assert.Equal(first.Conflicts, second.Conflicts);
        Assert.Equal(first.Counts, second.Counts);
        Assert.All(first.Changes, c => Assert.NotEqual(c.Before, c.After));
    }
}
