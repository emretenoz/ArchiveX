using ArchiveX.App.ViewModels;
using ArchiveX.Application.Automation;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 14 Automation page view model on a real library with real services (the localizer reads the real .resw files and throws
/// for a missing key): editor validation in both languages, dry run → apply → undo, duplicate-run prevention, watching, schedules.
/// </summary>
public class AutomationViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PresentationHost Host, AutomationViewModel Vm)> CreateAsync(string language = "en-US")
    {
        var host = await PresentationHost.CreateAsync(s => s.Replace(ServiceDescriptor.Singleton(new JobSchedulerOptions
        {
            RetryBaseDelay = TimeSpan.Zero,
            CheckpointInterval = TimeSpan.Zero,
            IdlePollInterval = TimeSpan.FromMilliseconds(50),
            ProgressEventInterval = TimeSpan.Zero,
        })), language);
        await host.Get<JobScheduler>().StartAsync(Ct);
        var vm = host.Get<AutomationViewModel>();
        await vm.LoadAsync();
        return (host, vm);
    }

    private static async Task SettleAsync(PresentationHost host)
    {
        var scheduler = host.Get<JobScheduler>();
        foreach (var job in await host.Get<IJobStore>().ListAsync(new JobListQuery { States = [JobState.Pending, JobState.Running] }, Ct))
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            await scheduler.WaitForSettledAsync(job.Id, cts.Token);
        }

        await Task.Delay(50, Ct); // the inline dispatcher runs the page refresh queued by the last job event
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            await Task.Delay(20, Ct);
        }
    }

    [Theory]
    [InlineData("en-US", "ext:pdf AND NOT name:taslak")]
    [InlineData("tr-TR", "uzantı:pdf ve değil ad:taslak")]
    public async Task The_editor_accepts_the_search_language_in_both_languages(string language, string condition)
    {
        var (host, vm) = await CreateAsync(language);
        using var _ = host;
        using var __ = vm;
        var tag = await host.Library.Tags.CreateAsync("Belge", null, Ct);
        await vm.LoadAsync();

        var error = await vm.SaveRuleAsync(null, new RuleEditorInput("Belgeler", null, condition, [new ActionDraft(AutomationActionKind.AddTag, tag.Id)], false, true, false));

        Assert.Null(error);
        var row = Assert.Single(vm.Rules);
        Assert.False(row.IsEnabled); // saved disabled
        Assert.Contains("pdf", row.ConditionText, StringComparison.Ordinal);
        Assert.Equal(host.Localizer.GetString("Automation_RuleDisabled"), row.StateText);
        Assert.True(vm.HasMessage);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Invalid_input_returns_a_localized_error_and_saves_nothing(string language)
    {
        var (host, vm) = await CreateAsync(language);
        using var _ = host;
        using var __ = vm;
        var tag = await host.Library.Tags.CreateAsync("T", null, Ct);
        await vm.LoadAsync();
        RuleEditorInput Input(string name, string condition, params ActionDraft[] actions) => new(name, null, condition, actions, false, false, false);

        string?[] errors =
        [
            await vm.SaveRuleAsync(null, Input("", "ext:pdf", new ActionDraft(AutomationActionKind.AddTag, tag.Id))),
            await vm.SaveRuleAsync(null, Input("r", "", new ActionDraft(AutomationActionKind.AddTag, tag.Id))),
            await vm.SaveRuleAsync(null, Input("r", "ext:pdf AND (", new ActionDraft(AutomationActionKind.AddTag, tag.Id))),
            await vm.SaveRuleAsync(null, Input("r", "tag:YokBöyle", new ActionDraft(AutomationActionKind.AddTag, tag.Id))),
            await vm.SaveRuleAsync(null, Input("r", "ext:pdf")),
            await vm.SaveRuleAsync(null, Input("r", "ext:pdf", new ActionDraft(AutomationActionKind.AddTag, null))),
            await vm.SaveRuleAsync(null, Input("r", "ext:pdf", new ActionDraft(AutomationActionKind.AddTag, tag.Id), new ActionDraft(AutomationActionKind.RemoveTag, tag.Id))),
        ];

        Assert.All(errors, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e));
            Assert.DoesNotContain("[", e!, StringComparison.Ordinal);
        });
        Assert.Equal(errors.Length, errors.Distinct().Count());
        Assert.Empty(vm.Rules);
        Assert.Empty(await host.Get<AutomationService>().ListRulesAsync(Ct));
    }

    [Fact]
    public async Task Dry_run_then_apply_then_undo_through_the_page()
    {
        var (host, vm) = await CreateAsync();
        using var _ = host;
        using var __ = vm;
        for (var i = 0; i < 5; i++)
        {
            await host.Library.AddReferencedAsync($"rapor{i}.pdf");
        }

        var tag = await host.Library.Tags.CreateAsync("Rapor", null, Ct);
        await vm.LoadAsync();
        Assert.Null(await vm.SaveRuleAsync(null, new RuleEditorInput("r", null, "ext:pdf", [new ActionDraft(AutomationActionKind.AddTag, tag.Id)], false, false, false)));
        vm.SelectedRule = vm.Rules[0];

        await vm.PreviewAsync(all: false);
        Assert.True(vm.IsBusy);
        await vm.PreviewAsync(all: false); // a second click while it runs starts nothing new
        await SettleAsync(host);
        await UntilAsync(() => vm.PreviewChanges.Count == 5 && !vm.IsBusy);

        Assert.True(vm.HasPreview);
        Assert.Equal(5, vm.PreviewChanges.Count);
        Assert.Equal(host.Localizer.GetString("Automation_PreviewNote"), vm.PreviewNote);
        Assert.True(vm.CanApplyPreview);
        Assert.Empty(await host.Library.Tags.GetTagsForItemAsync((await host.Library.Catalog.QueryItemsAsync(new(), Ct)).Items[0].Id, Ct));
        Assert.Single(vm.Runs);

        await vm.ApplyPreviewAsync();
        await SettleAsync(host);
        await UntilAsync(() => vm.Runs.Any(r => r.Mode == AutomationRunMode.Apply && r.CanRevert));
        Assert.Equal(5, (await host.Library.Tags.CountItemsAsync(Ct))[tag.Id]);
        var run = vm.Runs.First(r => r.Mode == AutomationRunMode.Apply);
        Assert.True(run.CanRevert);

        vm.SelectedRun = run;
        await vm.ShowPreviewAsync(run.Id);
        Assert.Equal(host.Localizer.GetString("Automation_RunNote"), vm.PreviewNote); // a real run is never shown as "nothing changed"
        Assert.False(vm.CanApplyPreview);
        await vm.RevertSelectedAsync();
        await SettleAsync(host);
        await UntilAsync(() => !vm.Runs.First(r => r.Id == run.Id).CanRevert && !vm.IsBusy);
        Assert.False((await host.Library.Tags.CountItemsAsync(Ct)).ContainsKey(tag.Id));
        Assert.False(vm.Runs.First(r => r.Id == run.Id).CanRevert);
        Assert.Contains(host.Localizer.Format("Automation_Reverted", "5"), vm.Runs.First(r => r.Id == run.Id).ResultText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Watching_and_schedules_are_saved_and_shown()
    {
        var (host, vm) = await CreateAsync("tr-TR");
        using var _ = host;
        using var __ = vm;
        Assert.False(vm.WatchingEnabled);

        await vm.SetWatchingAsync(true);
        await vm.SaveScheduleAsync(null, new ScheduleInput(ScanScheduleKind.Weekly, 60, 9 * 60 + 30, ScheduleDays.Monday | ScheduleDays.Friday, null, true));
        await vm.LoadAsync();

        Assert.True(vm.WatchingEnabled);
        Assert.True(await host.Get<IAutomationStore>().IsWatchingEnabledAsync(Ct));
        var row = Assert.Single(vm.Schedules);
        Assert.Contains(host.Localizer.GetString("Automation_AllFolders"), row.Text, StringComparison.Ordinal);
        Assert.Contains(new DateTime(2000, 1, 1, 9, 30, 0).ToString("t", System.Globalization.CultureInfo.CurrentCulture), row.Text, StringComparison.Ordinal); // times follow the regional format (CI: en-US)
        Assert.Contains(host.Localizer.GetString("Automation_ScheduleNever"), row.LastText, StringComparison.Ordinal);
        vm.SelectedSchedule = row;
        await vm.DeleteSelectedScheduleAsync();
        Assert.Empty(vm.Schedules);
    }

    [Fact]
    public async Task An_unreadable_stored_rule_is_listed_as_invalid()
    {
        var (host, vm) = await CreateAsync();
        using var _ = host;
        using var __ = vm;
        using (var c = host.Library.Connections.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO AutomationRules (id, name, sort_order, definition_json, created_utc, modified_utc) VALUES ('0190a000-0000-7000-8000-000000000001', 'eski', 1, '{\"version\":9}', 1, 1)";
            cmd.ExecuteNonQuery();
        }

        await vm.LoadAsync();

        var row = Assert.Single(vm.Rules);
        Assert.False(row.IsValid);
        Assert.Equal(host.Localizer.GetString("Automation_RuleInvalid"), row.ErrorText);
    }
}
