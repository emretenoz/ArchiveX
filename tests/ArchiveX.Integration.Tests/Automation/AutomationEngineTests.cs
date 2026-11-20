using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Automation.AutomationKit;

namespace ArchiveX.Integration.Tests.Automation;

/// <summary>
/// Phase 14 rule engine on real SQLite with the production services: rule persistence, dry-run equivalence (criterion 1),
/// revert (criterion 2), deterministic conflicts (criterion 5), idempotent actions and stale plans.
/// </summary>
public class AutomationEngineTests
{
    private static AutomationAction AddTag(Guid tag) => new(AutomationActionKind.AddTag, tag);

    private static AutomationAction RemoveTag(Guid tag) => new(AutomationActionKind.RemoveTag, tag);

    [Fact]
    public async Task A_rule_is_stored_disabled_and_reads_back_unchanged()
    {
        await using var kit = await CreateAsync();
        var tag = await kit.Library.Tags.CreateAsync("Fatura", null, Ct);
        var collection = await kit.Library.Collections.CreateAsync("Belgeler", null, null, Ct);
        var condition = SearchExpression.All(Ext("pdf"), SearchExpression.Not(NameContains("taslak")));

        var rule = await kit.RuleAsync("Faturalar", condition, AutomationTriggers.AfterImport, enabled: false,
            AddTag(tag.Id), new AutomationAction(AutomationActionKind.AddToCollection, collection.Id), new AutomationAction(AutomationActionKind.SetFavorite));

        var stored = Assert.Single(await kit.Service.ListRulesAsync(Ct));
        Assert.True(stored.IsValid);
        Assert.False(stored.IsEnabled);
        Assert.Equal(1, stored.Version);
        Assert.Equal(condition, stored.Rule!.Condition);
        Assert.Equal(["Fatura", "Belgeler", null], stored.Rule.Actions.Select(a => a.TargetName));
        Assert.Equal(AutomationTriggers.AfterImport, stored.Rule.Triggers);
        Assert.Null(stored.Rule.EnabledUtc);

        var edited = await kit.Service.UpdateRuleAsync(rule.Id, 1, new AutomationRuleDraft("Faturalar 2", condition, [AddTag(tag.Id)]) { IsEnabled = true }, Ct);
        Assert.Equal(2, edited.Version);
        Assert.NotNull(edited.EnabledUtc);
        await Assert.ThrowsAsync<CatalogConflictException>(() => kit.Service.UpdateRuleAsync(rule.Id, 1, new AutomationRuleDraft("x", condition, [AddTag(tag.Id)]), Ct));

        await kit.Service.SetEnabledAsync(rule.Id, false, Ct);
        Assert.False((await kit.Store.GetRuleAsync(rule.Id, Ct))!.IsEnabled);
        Assert.True(await kit.Service.DeleteRuleAsync(rule.Id, Ct));
        Assert.Empty(await kit.Service.ListRulesAsync(Ct));
    }

    [Fact]
    public async Task Rules_refer_only_to_existing_tags_and_manual_collections()
    {
        await using var kit = await CreateAsync();
        var smart = await kit.Library.Collections.CreateSmartAsync("Akıllı", new ItemQuery { FavoritesOnly = true }, null, null, Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => kit.RuleAsync("x", NameContains("a"), actions: AddTag(Guid.NewGuid())));
        await Assert.ThrowsAsync<ArgumentException>(() => kit.RuleAsync("x", NameContains("a"), actions: new AutomationAction(AutomationActionKind.AddToCollection, Guid.NewGuid())));
        var smartError = await Assert.ThrowsAsync<ArgumentException>(() => kit.RuleAsync("x", NameContains("a"), actions: new AutomationAction(AutomationActionKind.AddToCollection, smart.Id)));
        Assert.Contains("smart", smartError.Message, StringComparison.OrdinalIgnoreCase);
        await Assert.ThrowsAsync<ArgumentException>(() => kit.RuleAsync("x", NameContains("a")));
        Assert.Empty(await kit.Service.ListRulesAsync(Ct));
    }

    [Fact]
    public async Task A_dry_run_changes_nothing()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(40, i => $"rapor-{i}.pdf");
        var tag = await kit.Library.Tags.CreateAsync("Rapor", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("pdf"), actions: [AddTag(tag.Id), new AutomationAction(AutomationActionKind.SetFavorite)]);
        var before = kit.Snapshot();

        var preview = await kit.PreviewAsync(rule.Id);

        Assert.Equal(before, kit.Snapshot());
        Assert.Equal(AutomationRunMode.Preview, preview.Mode);
        Assert.Equal(AutomationRunState.Completed, preview.State);
        Assert.Equal(40, preview.ItemsMatched);
        Assert.Equal(80, preview.Changes);
        Assert.All(await kit.ChangesAsync(preview.Id), c => Assert.Equal(AutomationChangeState.Planned, c.State));
        Assert.False(preview.CanRevert);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Service.RevertAsync(preview.Id, Ct));
    }

    /// <summary>Criterion 1: a dry run lists exactly the changes a real run on the same state makes (random catalogs and rules).</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Dry_run_equals_real_run_on_the_same_state(int seed)
    {
        await using var kit = await CreateAsync();
        var random = new Random(seed);
        var words = new[] { "rapor", "fatura", "tatil", "proje", "yedek" };
        var exts = new[] { "pdf", "jpg", "txt", "docx" };
        var items = await kit.AddItemsAsync(1_300, i => $"{words[random.Next(words.Length)]}-{i}.{exts[random.Next(exts.Length)]}");
        var tags = new List<Guid>();
        for (var t = 0; t < 3; t++)
        {
            tags.Add((await kit.Library.Tags.CreateAsync("t" + t, null, Ct)).Id);
        }

        var collection = (await kit.Library.Collections.CreateAsync("c", null, null, Ct)).Id;
        foreach (var item in items.Where(_ => random.Next(4) == 0))
        {
            await kit.Library.Tags.AssignAsync(tags[random.Next(3)], [item.Id], Ct);
        }

        await kit.Library.Collections.AddItemsAsync(collection, items.Where(_ => random.Next(5) == 0).Select(i => i.Id).ToList(), Ct);
        await kit.Library.Catalog.SetFavoriteAsync(items.Where(_ => random.Next(6) == 0).Select(i => i.Id).ToList(), true, Ct);

        AutomationAction RandomAction()
        {
            return random.Next(6) switch
            {
                0 => AddTag(tags[random.Next(3)]),
                1 => RemoveTag(tags[random.Next(3)]),
                2 => new AutomationAction(AutomationActionKind.AddToCollection, collection),
                3 => new AutomationAction(AutomationActionKind.RemoveFromCollection, collection),
                4 => new AutomationAction(AutomationActionKind.SetFavorite),
                _ => new AutomationAction(AutomationActionKind.ClearFavorite),
            };
        }

        var ruleIds = new List<Guid>();
        for (var r = 0; r < 5; r++)
        {
            var condition = random.Next(3) switch
            {
                0 => NameContains(words[random.Next(words.Length)]),
                1 => SearchExpression.Any(Ext(exts[random.Next(exts.Length)]), HasTag(tags[random.Next(3)])),
                _ => SearchExpression.All(SearchExpression.Not(Ext(exts[random.Next(exts.Length)])), NameContains("-1")),
            };
            var actions = new List<AutomationAction>();
            while (actions.Count < 1 + random.Next(3))
            {
                var a = RandomAction();
                if (actions.All(x => (x.Slot, x.TargetId) != (a.Slot, a.TargetId)))
                {
                    actions.Add(a);
                }
            }

            ruleIds.Add((await kit.RuleAsync("r" + r, condition, AutomationTriggers.None, enabled: true, [.. actions])).Id);
        }

        var before = kit.Snapshot();
        var preview = await kit.PreviewAsync();
        Assert.Equal(before, kit.Snapshot());
        var real = await kit.RunAsync(preview.Id);

        var planned = (await kit.ChangesAsync(preview.Id)).Select(c => (c.ItemId, c.RuleId, c.Kind, c.TargetId, c.Before, c.After)).ToList();
        var applied = (await kit.ChangesAsync(real.Id)).Select(c => (c.ItemId, c.RuleId, c.Kind, c.TargetId, c.Before, c.After)).ToList();
        Assert.NotEmpty(planned);
        Assert.Equal(planned, applied); // same changes, same order
        Assert.All(await kit.ChangesAsync(real.Id), c => Assert.Equal(AutomationChangeState.Applied, c.State));
        var plannedConflicts = (await kit.ConflictsAsync(preview.Id)).Select(c => (c.ItemId, c.Slot, c.TargetId, c.WinnerRuleId, c.LoserRuleId)).ToList();
        Assert.Equal(plannedConflicts, (await kit.ConflictsAsync(real.Id)).Select(c => (c.ItemId, c.Slot, c.TargetId, c.WinnerRuleId, c.LoserRuleId)).ToList());
        Assert.Equal((preview.ItemsMatched, preview.Changes, preview.Satisfied, preview.Duplicates, preview.Conflicts),
            (real.ItemsMatched, real.Changes, real.Satisfied, real.Duplicates, real.Conflicts));
        Assert.Equal(0, real.Stale);
        Assert.True(real.MatchesPreview);

        // The real changes are in the catalog: undoing them gives back exactly the state the dry run saw.
        Assert.NotEqual(before, kit.Snapshot());
        var reverted = await kit.RevertAsync(real.Id);
        Assert.Equal(AutomationRevertState.Reverted, reverted.RevertState);
        Assert.Equal(real.Changes, reverted.Reverted);
        Assert.Equal(before, kit.Snapshot());
    }

    [Fact]
    public async Task Conflicts_resolve_by_precedence_and_are_recorded()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(10, i => $"foto-{i}.jpg");
        var tag = await kit.Library.Tags.CreateAsync("Seçilmiş", null, Ct);
        var add = await kit.RuleAsync("Ekle", Ext("jpg"), enabled: true, actions: AddTag(tag.Id));
        var remove = await kit.RuleAsync("Kaldır", NameContains("foto-1"), enabled: true, actions: RemoveTag(tag.Id));

        var first = await kit.RunAsync(null);
        Assert.Equal(10, first.Changes);
        var conflict = Assert.Single(await kit.ConflictsAsync(first.Id)); // only foto-1 matches both
        Assert.Equal((add.Id, AutomationActionKind.AddTag, remove.Id, AutomationActionKind.RemoveTag), (conflict.WinnerRuleId, conflict.WinnerKind, conflict.LoserRuleId, conflict.LoserKind));
        Assert.Equal("foto-1.jpg", conflict.ItemName);
        Assert.Equal("Seçilmiş", conflict.TargetName);
        await kit.RevertAsync(first.Id);

        // Moving "Kaldır" first makes it win, deterministically, on every run.
        await kit.Service.MoveRuleAsync(remove.Id, -1, Ct);
        var second = await kit.RunAsync(null);
        var third = await kit.PreviewAsync();
        Assert.Equal(9, second.Changes);
        Assert.Equal(remove.Id, Assert.Single(await kit.ConflictsAsync(second.Id)).WinnerRuleId);
        Assert.Equal(remove.Id, Assert.Single(await kit.ConflictsAsync(third.Id)).WinnerRuleId);
        Assert.DoesNotContain(items[1].Id, (await kit.ChangesAsync(second.Id)).Select(c => c.ItemId));
    }

    [Fact]
    public async Task Running_a_rule_again_changes_nothing()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(30, i => $"n{i}.txt");
        var tag = await kit.Library.Tags.CreateAsync("Not", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: [AddTag(tag.Id), new AutomationAction(AutomationActionKind.SetFavorite)]);

        var first = await kit.RunAsync(null, rule.Id);
        var after = kit.Snapshot();
        var second = await kit.RunAsync(null, rule.Id);

        Assert.Equal(60, first.Changes);
        Assert.Equal(0, second.Changes);
        Assert.Equal(60, second.Satisfied);
        Assert.Empty(await kit.ChangesAsync(second.Id));
        Assert.Equal(after, kit.Snapshot());
        Assert.False(second.CanRevert); // nothing to undo
    }

    [Fact]
    public async Task Every_action_kind_is_reverted_exactly()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(4, i => $"x{i}.dat");
        var keepTag = await kit.Library.Tags.CreateAsync("eski", null, Ct);
        var newTag = await kit.Library.Tags.CreateAsync("yeni", null, Ct);
        var keep = await kit.Library.Collections.CreateAsync("Kalan", null, null, Ct);
        var target = await kit.Library.Collections.CreateAsync("Hedef", null, null, Ct);
        await kit.Library.Tags.AssignAsync(keepTag.Id, items.Select(i => i.Id).ToList(), Ct);
        kit.Library.Clock.UtcNow = kit.Library.Clock.UtcNow.AddDays(-30);
        await kit.Library.Collections.AddItemsAsync(keep.Id, items.Select(i => i.Id).ToList(), Ct); // membership time to be restored
        kit.Library.Clock.UtcNow = kit.Library.Clock.UtcNow.AddDays(30);
        await kit.Library.Catalog.SetFavoriteAsync([items[0].Id, items[1].Id], true, Ct);
        var rule = await kit.RuleAsync("hepsi", Ext("dat"), actions:
        [
            AddTag(newTag.Id), RemoveTag(keepTag.Id),
            new AutomationAction(AutomationActionKind.AddToCollection, target.Id), new AutomationAction(AutomationActionKind.RemoveFromCollection, keep.Id),
            new AutomationAction(AutomationActionKind.ClearFavorite),
        ]);
        var before = kit.Snapshot();

        var run = await kit.RunAsync(null, rule.Id);
        Assert.Equal(4 * 4 + 2, run.Changes);
        Assert.Equal(2, run.Satisfied);
        Assert.Equal(5, (await kit.Store.CountChangesByKindAsync(run.Id, Ct)).Count);

        var reverted = await kit.RevertAsync(run.Id);
        Assert.Equal(AutomationRevertState.Reverted, reverted.RevertState);
        Assert.Equal(before, kit.Snapshot()); // tags, memberships (with their original time), favorites and search documents

        var favorite = await kit.RuleAsync("yıldız", NameContains("x3"), actions: new AutomationAction(AutomationActionKind.SetFavorite));
        var set = await kit.RunAsync(null, favorite.Id);
        Assert.Equal(1, set.Changes);
        Assert.Equal(AutomationActionKind.SetFavorite, Assert.Single(await kit.ChangesAsync(set.Id)).Kind);
        await kit.RevertAsync(set.Id);
        Assert.Equal(before, kit.Snapshot());
    }

    [Fact]
    public async Task Undo_is_idempotent_and_never_overwrites_later_changes()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(6, i => $"belge{i}.pdf");
        var tag = await kit.Library.Tags.CreateAsync("Arşiv", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("pdf"), actions: [AddTag(tag.Id), new AutomationAction(AutomationActionKind.SetFavorite)]);
        var run = await kit.RunAsync(null, rule.Id);
        Assert.Equal(12, run.Changes);

        // After the run, the user changes some of the same facts by hand, deletes an item, and deletes the rule.
        await kit.Library.Tags.UnassignAsync(tag.Id, [items[0].Id], Ct);       // tag already removed by the user
        await kit.Library.Catalog.SetFavoriteAsync([items[1].Id], false, Ct);   // favorite cleared by the user
        kit.Exec("DELETE FROM FileLocations WHERE item_id = $id; DELETE FROM LibraryItems WHERE id = $id", ("$id", items[2].Id.ToString("D")));
        Assert.True(await kit.Service.DeleteRuleAsync(rule.Id, Ct));

        var reverted = await kit.RevertAsync(run.Id);

        Assert.Equal(AutomationRevertState.Partial, reverted.RevertState);
        Assert.Equal(12 - 1 - 1 - 2, reverted.Reverted);
        Assert.Equal(2, reverted.KeptChanged);
        Assert.Equal(2, reverted.KeptGone);
        var changes = await kit.ChangesAsync(run.Id);
        Assert.Equal(2, changes.Count(c => c.State == AutomationChangeState.KeptChanged));
        Assert.Equal(2, changes.Count(c => c.State == AutomationChangeState.KeptGone));
        Assert.Equal(0, kit.Scalar("SELECT count(*) FROM ItemTags"));
        Assert.Equal(0, kit.Scalar("SELECT count(*) FROM LibraryItems WHERE is_favorite = 1"));

        // Undo again: nothing left to undo, nothing toggles.
        var snapshot = kit.Snapshot();
        await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Service.RevertAsync(run.Id, Ct));
        Assert.Equal(0, (await kit.Store.RevertBatchAsync(run.Id, 500, kit.Library.Clock.UtcNow, Ct)).Processed);
        Assert.Equal(snapshot, kit.Snapshot());
    }

    [Fact]
    public async Task A_user_change_after_the_run_survives_undo_when_it_re_set_the_same_value()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(2, i => $"a{i}.jpg");
        var tag = await kit.Library.Tags.CreateAsync("T", null, Ct);
        await kit.Library.Tags.AssignAsync(tag.Id, [items[0].Id], Ct);
        var rule = await kit.RuleAsync("r", Ext("jpg"), actions: RemoveTag(tag.Id));
        var run = await kit.RunAsync(null, rule.Id);
        Assert.Equal(1, run.Changes);
        await kit.Library.Tags.AssignAsync(tag.Id, [items[0].Id], Ct); // the user put the tag back

        var reverted = await kit.RevertAsync(run.Id);

        Assert.Equal(1, reverted.KeptChanged); // not inserted twice, reported
        Assert.Equal(1, kit.Scalar("SELECT count(*) FROM ItemTags"));
    }

    [Fact]
    public async Task Undo_works_after_a_restart_and_after_the_rule_was_edited()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(5, i => $"r{i}.png");
        var tag = await kit.Library.Tags.CreateAsync("Resim", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("png"), actions: AddTag(tag.Id));
        var before = kit.Snapshot();
        var run = await kit.RunAsync(null, rule.Id);
        await kit.Service.UpdateRuleAsync(rule.Id, 1, new AutomationRuleDraft("başka", Ext("jpg"), [new AutomationAction(AutomationActionKind.SetFavorite)]), Ct);

        await kit.CrashAndReopenAsync();
        var reverted = await kit.RevertAsync(run.Id);

        Assert.Equal(5, reverted.Reverted);
        Assert.Equal(before, kit.Snapshot());
        Assert.Equal("r", Assert.Single(reverted.Rules).Name); // history keeps the rule as it ran
    }

    [Fact]
    public async Task A_stale_plan_is_detected_and_explained()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(8, i => $"s{i}.txt");
        var tag = await kit.Library.Tags.CreateAsync("S", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: AddTag(tag.Id));
        var preview = await kit.PreviewAsync(rule.Id);
        Assert.Equal(8, preview.Changes);

        // The catalog changes after the dry run: the real run recomputes and reports the difference.
        await kit.Library.Tags.AssignAsync(tag.Id, [items[0].Id, items[1].Id], Ct);
        var real = await kit.RunAsync(preview.Id);
        Assert.Equal(6, real.Changes);
        Assert.False(real.MatchesPreview);

        // A rule edited after the dry run makes the dry run unusable.
        var preview2 = await kit.PreviewAsync(rule.Id);
        await kit.Service.UpdateRuleAsync(rule.Id, 1, new AutomationRuleDraft("r", Ext("pdf"), [AddTag(tag.Id)]), Ct);
        await Assert.ThrowsAsync<AutomationPreviewOutdatedException>(() => kit.Service.RunAsync(null, preview2.Id, Ct));
    }

    [Fact]
    public async Task Values_changed_between_planning_and_applying_are_stale_not_applied()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(3, i => $"k{i}.txt");
        var tag = await kit.Library.Tags.CreateAsync("K", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: AddTag(tag.Id));
        kit.RunHandler.BeforeBatchCommit = async (_, _) =>
            await kit.Library.Tags.AssignAsync(tag.Id, [items[1].Id], CancellationToken.None); // the user tags one item meanwhile
        try
        {
            var run = await kit.RunAsync(null, rule.Id);
            Assert.Equal(2, run.Changes);
            Assert.Equal(1, run.Stale);
            Assert.Equal(AutomationChangeState.Stale, (await kit.ChangesAsync(run.Id)).Single(c => c.ItemId == items[1].Id).State);
            await kit.RevertAsync(run.Id);
            Assert.Equal(1, kit.Scalar("SELECT count(*) FROM ItemTags")); // the user's own tag stays
        }
        finally
        {
            kit.RunHandler.BeforeBatchCommit = null;
        }
    }

    [Fact]
    public async Task Repeated_requests_do_not_start_duplicate_runs()
    {
        await using var kit = await CreateAsync(start: false);
        await kit.AddItemsAsync(3, i => $"d{i}.txt");
        var tag = await kit.Library.Tags.CreateAsync("D", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: AddTag(tag.Id));

        var first = await kit.Service.RunAsync([rule.Id], null, Ct);
        var second = await kit.Service.RunAsync([rule.Id], null, Ct);
        var third = await kit.Service.PreviewAsync([rule.Id], Ct);

        Assert.Equal(AutomationStartStatus.Started, first.Status);
        Assert.Equal(AutomationStartStatus.AlreadyRunning, second.Status);
        Assert.Equal(AutomationStartStatus.AlreadyRunning, third.Status);
        Assert.Equal(first.Job!.Id, second.Job!.Id);
        await kit.Scheduler.StartAsync(Ct);
        await kit.Scheduler.WaitAsync(first.Job.Id);
        Assert.Equal(3, kit.Scalar("SELECT count(*) FROM ItemTags"));
        Assert.Equal(1, kit.Scalar("SELECT count(*) FROM AutomationRuns"));
    }

    [Fact]
    public async Task Trashed_items_are_not_evaluated()
    {
        await using var kit = await CreateAsync();
        var items = await kit.AddItemsAsync(4, i => $"t{i}.txt");
        await kit.Library.Catalog.MoveToTrashAsync([items[0].Id], Ct);
        var tag = await kit.Library.Tags.CreateAsync("T", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: AddTag(tag.Id));

        var run = await kit.RunAsync(null, rule.Id);

        Assert.Equal(3, run.ItemsMatched);
        Assert.DoesNotContain(items[0].Id, (await kit.ChangesAsync(run.Id)).Select(c => c.ItemId));
    }

    [Fact]
    public async Task Large_previews_are_paged()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(2_600, i => $"p{i}.txt");
        var tag = await kit.Library.Tags.CreateAsync("P", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: AddTag(tag.Id));
        var preview = await kit.PreviewAsync(rule.Id);

        var page = await kit.Store.ListChangesAsync(preview.Id, null, 100, Ct);
        Assert.Equal(100, page.Items.Count);
        Assert.NotNull(page.NextAfterSeq);
        var next = await kit.Store.ListChangesAsync(preview.Id, page.NextAfterSeq, 100, Ct);
        Assert.True(next.Items[0].Seq > page.Items[^1].Seq);
        Assert.Equal(500, (await kit.Store.ListChangesAsync(preview.Id, null, 100_000, Ct)).Items.Count); // page size capped
        Assert.Equal(2_600, (await kit.ChangesAsync(preview.Id)).Count);
        Assert.Equal(2_600, (await kit.Store.CountChangesByKindAsync(preview.Id, Ct))[AutomationActionKind.AddTag]);
    }

    [Fact]
    public async Task A_deleted_target_is_reported_as_invalid_not_applied()
    {
        await using var kit = await CreateAsync();
        await kit.AddItemsAsync(3, i => $"g{i}.txt");
        var tag = await kit.Library.Tags.CreateAsync("Gidecek", null, Ct);
        var other = await kit.Library.Tags.CreateAsync("Kalacak", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: [AddTag(tag.Id), AddTag(other.Id)]);
        await kit.Library.Tags.DeleteAsync(tag.Id, Ct);

        var run = await kit.RunAsync(null, rule.Id);

        Assert.Equal(3, run.InvalidTargets);
        Assert.Equal(3, run.Changes);
        Assert.All(await kit.ChangesAsync(run.Id), c => Assert.Equal(other.Id, c.TargetId));
    }
}
