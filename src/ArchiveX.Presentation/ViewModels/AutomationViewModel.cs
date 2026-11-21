using System.Collections.ObjectModel;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

public sealed record RuleRow(Guid Id, string Name, string ConditionText, string ActionsText, string TriggersText, bool IsEnabled, bool IsValid, string? ErrorText, int Version)
{
    public string StateText { get; init; } = string.Empty;
}

public sealed record RunRow(Guid Id, string Title, string Detail, string ResultText, bool CanRevert, bool IsPreview, bool IsActive, AutomationRunMode Mode);

public sealed record ChangeRow(string ItemName, string ActionText, string RuleName, string StateText);

public sealed record ConflictRow(string ItemName, string Text);

public sealed record ScheduleRow(Guid Id, string Text, string LastText, bool IsEnabled);

public sealed record OptionRow(Guid? Id, string Label);

/// <summary>One action line of the rule editor: an action kind and (for tags and collections) its target.</summary>
public sealed record ActionDraft(AutomationActionKind Kind, Guid? TargetId);

/// <summary>What the rule editor returns; validated by <see cref="AutomationViewModel.ValidateAsync"/> before anything is saved.</summary>
public sealed record RuleEditorInput(string Name, string? Description, string ConditionText, IReadOnlyList<ActionDraft> Actions, bool AfterImport, bool AfterScan, bool IsEnabled);

/// <summary>Values of the schedule editor.</summary>
public sealed record ScheduleInput(ScanScheduleKind Kind, int IntervalMinutes, int TimeOfDayMinutes, ScheduleDays Days, Guid? SourceId, bool IsEnabled);

/// <summary>
/// Automation page (Phase 14): rules (create, edit, enable, order, dry run, run), the dry-run preview (paged, never implies a change),
/// run history with undo, folder watching and scheduled scans. Every operation goes through <see cref="AutomationService"/> and the
/// job engine; nothing here reads or writes the database on the UI thread.
/// </summary>
public sealed partial class AutomationViewModel : ObservableObject, IDisposable
{
    public const int PreviewPageSize = 100;

    private readonly AutomationService _automation;
    private readonly ITagService _tags;
    private readonly ICollectionService _collections;
    private readonly ISourceService _sources;
    private readonly IJobScheduler _scheduler;
    private readonly AutomationMonitor _monitor;
    private readonly ILocalizer _l;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<AutomationViewModel> _logger;
    private readonly Dictionary<Guid, string> _ruleNames = [];
    private Dictionary<Guid, string> _tagNames = [];
    private Dictionary<Guid, string> _collectionNames = [];
    private Dictionary<Guid, string> _sourceNames = [];
    private long? _previewAfter;
    private bool _subscribed;

    public AutomationViewModel(AutomationService automation, ITagService tags, ICollectionService collections, ISourceService sources, IJobScheduler scheduler,
        AutomationMonitor monitor, ILocalizer localizer, IUiDispatcher dispatcher, ILogger<AutomationViewModel> logger)
    {
        _automation = automation;
        _tags = tags;
        _collections = collections;
        _sources = sources;
        _scheduler = scheduler;
        _monitor = monitor;
        _l = localizer;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public ObservableCollection<RuleRow> Rules { get; } = [];

    public ObservableCollection<RunRow> Runs { get; } = [];

    public ObservableCollection<ChangeRow> PreviewChanges { get; } = [];

    public ObservableCollection<ConflictRow> PreviewConflicts { get; } = [];

    public ObservableCollection<ScheduleRow> Schedules { get; } = [];

    /// <summary>Tag targets for the editor.</summary>
    public ObservableCollection<OptionRow> TagOptions { get; } = [];

    /// <summary>Manual collections only (a smart collection's contents come from its filter).</summary>
    public ObservableCollection<OptionRow> CollectionOptions { get; } = [];

    /// <summary>"All folders" plus every registered folder (schedule editor).</summary>
    public ObservableCollection<OptionRow> SourceOptions { get; } = [];

    [ObservableProperty]
    public partial RuleRow? SelectedRule { get; set; }

    [ObservableProperty]
    public partial RunRow? SelectedRun { get; set; }

    [ObservableProperty]
    public partial ScheduleRow? SelectedSchedule { get; set; }

    [ObservableProperty]
    public partial bool HasRuleSelection { get; set; }

    [ObservableProperty]
    public partial bool HasRunSelection { get; set; }

    [ObservableProperty]
    public partial bool CanRevertSelected { get; set; }

    [ObservableProperty]
    public partial bool CanCancelSelected { get; set; }

    [ObservableProperty]
    public partial bool HasScheduleSelection { get; set; }

    [ObservableProperty]
    public partial bool HasRules { get; set; }

    [ObservableProperty]
    public partial bool HasNoRules { get; set; }

    [ObservableProperty]
    public partial bool HasNoRuns { get; set; }

    [ObservableProperty]
    public partial bool HasNoSchedules { get; set; }

    /// <summary>A manual run, dry run or undo is queued or running: run buttons are disabled (no duplicate runs).</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsIdle { get; set; } = true;

    [ObservableProperty]
    public partial string BusyText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasPreview { get; set; }

    [ObservableProperty]
    public partial string PreviewTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PreviewSummary { get; set; } = string.Empty;

    /// <summary>Says plainly whether the shown changes were made (real run) or only planned (dry run).</summary>
    [ObservableProperty]
    public partial string PreviewNote { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasPreviewConflicts { get; set; }

    [ObservableProperty]
    public partial bool HasMorePreview { get; set; }

    [ObservableProperty]
    public partial bool CanApplyPreview { get; set; }

    [ObservableProperty]
    public partial Guid? PreviewRunId { get; set; }

    [ObservableProperty]
    public partial bool WatchingEnabled { get; set; }

    [ObservableProperty]
    public partial string WatchStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnSelectedRuleChanged(RuleRow? value) => HasRuleSelection = value is not null;

    partial void OnSelectedRunChanged(RunRow? value)
    {
        HasRunSelection = value is not null;
        CanRevertSelected = value is { CanRevert: true } && !IsBusy;
        CanCancelSelected = value is { IsActive: true };
    }

    partial void OnSelectedScheduleChanged(ScheduleRow? value) => HasScheduleSelection = value is not null;

    partial void OnIsBusyChanged(bool value)
    {
        IsIdle = !value;
        CanRevertSelected = SelectedRun is { CanRevert: true } && !value;
        CanApplyPreview = HasPreview && PreviewRunId is not null && !value;
    }

    // ================================================================== loading

    public async Task LoadAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            _scheduler.JobChanged += OnJobChanged;
        }

        try
        {
            await LoadOptionsAsync();
            await LoadRulesAsync();
            await LoadRunsAsync();
            await LoadSchedulesAsync();
            WatchingEnabled = await _automation.Store.IsWatchingEnabledAsync();
            UpdateWatchStatus();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        }
    }

    private async Task LoadOptionsAsync()
    {
        var tags = await _tags.ListAsync();
        var collections = await _collections.ListAllAsync();
        var sources = await _sources.ListSourcesAsync();
        _tagNames = tags.ToDictionary(t => t.Id, t => t.Name);
        _collectionNames = collections.ToDictionary(c => c.Id, c => c.Name);
        _sourceNames = sources.ToDictionary(s => s.Id, s => s.DisplayName);
        TagOptions.Clear();
        foreach (var tag in tags)
        {
            TagOptions.Add(new OptionRow(tag.Id, tag.Name));
        }

        CollectionOptions.Clear();
        foreach (var collection in collections.Where(c => !c.IsSmart))
        {
            CollectionOptions.Add(new OptionRow(collection.Id, collection.Name));
        }

        SourceOptions.Clear();
        SourceOptions.Add(new OptionRow(null, _l.GetString("Automation_AllFolders")));
        foreach (var source in sources.Where(s => !s.IsRemoved))
        {
            SourceOptions.Add(new OptionRow(source.Id, source.DisplayName));
        }
    }

    private async Task LoadRulesAsync()
    {
        var selected = SelectedRule?.Id;
        var stored = await _automation.ListRulesAsync();
        Rules.Clear();
        _ruleNames.Clear();
        foreach (var s in stored)
        {
            _ruleNames[s.Id] = s.Name;
            if (s.Rule is { } rule)
            {
                Rules.Add(new RuleRow(s.Id, s.Name, SearchSyntax.Format(rule.Condition, ReferenceName), ActionsText(rule.Actions), TriggersText(rule.Triggers),
                    s.IsEnabled, true, null, s.Version)
                {
                    StateText = _l.GetString(s.IsEnabled ? "Automation_RuleEnabled" : "Automation_RuleDisabled"),
                });
            }
            else
            {
                Rules.Add(new RuleRow(s.Id, s.Name, string.Empty, string.Empty, string.Empty, s.IsEnabled, false, _l.GetString("Automation_RuleInvalid"), s.Version)
                {
                    StateText = _l.GetString("Automation_RuleInvalidState"),
                });
            }
        }

        HasRules = Rules.Count > 0;
        HasNoRules = !HasRules;
        SelectedRule = Rules.FirstOrDefault(r => r.Id == selected);
    }

    private async Task LoadRunsAsync()
    {
        var selected = SelectedRun?.Id;
        var runs = await _automation.Store.ListRunsAsync(50);
        Runs.Clear();
        foreach (var run in runs)
        {
            Runs.Add(ToRow(run));
        }

        HasNoRuns = Runs.Count == 0;
        SelectedRun = Runs.FirstOrDefault(r => r.Id == selected);
        IsBusy = runs.Any(r => !r.IsFinished && r.Trigger == AutomationTriggerKind.Manual) || runs.Any(r => r.RevertState == AutomationRevertState.Reverting);
        if (!IsBusy)
        {
            BusyText = string.Empty;
        }
    }

    private async Task LoadSchedulesAsync()
    {
        var selected = SelectedSchedule?.Id;
        Schedules.Clear();
        foreach (var schedule in await _automation.Store.ListSchedulesAsync())
        {
            Schedules.Add(new ScheduleRow(schedule.Id, ScheduleText(schedule), ScheduleLastText(schedule), schedule.IsEnabled));
        }

        HasNoSchedules = Schedules.Count == 0;
        SelectedSchedule = Schedules.FirstOrDefault(s => s.Id == selected);
    }

    private void UpdateWatchStatus()
    {
        var status = _monitor.GetWatchStatus();
        WatchStatusText = !WatchingEnabled
            ? _l.GetString("Automation_WatchOff")
            : status.Count == 0 ? _l.GetString("Automation_WatchStarting")
            : _l.Format("Automation_WatchOn", N(status.Count(s => s.IsWatching)), N(status.Count(s => !s.IsWatching)));
    }

    private void OnJobChanged(object? sender, JobChangedEventArgs e)
    {
        if (e.Job.Kind is not (JobKind.AutomationRun or JobKind.AutomationRevert))
        {
            return;
        }

        var job = e.Job;
        var progress = e.LiveProgress;
        _dispatcher.TryEnqueue(async () =>
        {
            try
            {
                if (progress is not null)
                {
                    BusyText = _l.Format("Automation_Progress", N(progress.ItemsDone));
                    return;
                }

                if (JobTransitions.IsActive(job.State))
                {
                    return;
                }

                await LoadRunsAsync();
                if (job.Kind == JobKind.AutomationRun && PreviewRunId is { } preview && JobJson.Deserialize<AutomationRunPayload>(job.PayloadJson, "payload").RunId == preview)
                {
                    await ShowPreviewAsync(preview);
                }
                else if (job.Kind == JobKind.AutomationRun && job.State == JobState.Completed)
                {
                    var runId = JobJson.Deserialize<AutomationRunPayload>(job.PayloadJson, "payload").RunId;
                    if (await _automation.Store.GetRunAsync(runId) is { Mode: AutomationRunMode.Apply } run)
                    {
                        Show(run.Stale > 0 || run.MatchesPreview == false ? NoticeSeverity.Warning : NoticeSeverity.Success, RunResultText(run));
                    }
                }
                else if (job.Kind == JobKind.AutomationRevert && job.State == JobState.Completed)
                {
                    var runId = JobJson.Deserialize<AutomationRevertPayload>(job.PayloadJson, "payload").RunId;
                    if (await _automation.Store.GetRunAsync(runId) is { } run)
                    {
                        Show(run.RevertState == AutomationRevertState.Reverted ? NoticeSeverity.Success : NoticeSeverity.Warning, RevertResultText(run));
                    }
                }
            }
            catch (Exception ex) when (IsExpected(ex) || ex is JobFailedException)
            {
                _logger.LogWarning(ex, "Automation page refresh failed");
            }
        });
    }

    public void Dispose()
    {
        if (_subscribed)
        {
            _scheduler.JobChanged -= OnJobChanged;
            _subscribed = false;
        }
    }

    // ================================================================== rules

    /// <summary>
    /// Validates editor input: the condition is the Phase 12 search language (Turkish or English field names), tag, collection and
    /// folder names are resolved to ids; returns the draft or a localized error. The user's text is never changed.
    /// </summary>
    public async Task<(AutomationRuleDraft? Draft, string? Error)> ValidateAsync(RuleEditorInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            return (null, _l.GetString("Automation_Error_Name"));
        }

        if (input.Name.Trim().Length > AutomationRule.MaxNameLength)
        {
            return (null, _l.Format("Automation_Error_NameLength", N(AutomationRule.MaxNameLength)));
        }

        if (string.IsNullOrWhiteSpace(input.ConditionText))
        {
            return (null, _l.GetString("Automation_Error_Condition"));
        }

        var parsed = SearchSyntax.Parse(input.ConditionText);
        if (!parsed.Success)
        {
            return (null, _l.Format("Search_Error_" + parsed.Error!.Code, (parsed.Error.Position + 1).ToString(CultureInfo.CurrentCulture), UntrustedText.ForDisplay(parsed.Error.Token, 40)));
        }

        var resolved = await SearchReferenceResolver.ResolveAsync(parsed.Expression, _tags, _collections, _sources);
        if (!resolved.Success)
        {
            return (null, string.Join(" ", resolved.Problems.Select(p =>
                _l.Format((p.Problem == ReferenceProblem.Ambiguous ? "Search_Error_Ambiguous_" : "Search_Error_NotFound_") + p.Field, UntrustedText.ForDisplay(p.Name, 60)))));
        }

        if (resolved.Expression is null)
        {
            return (null, _l.GetString("Automation_Error_Condition"));
        }

        if (input.Actions.Count == 0)
        {
            return (null, _l.GetString("Automation_Error_NoAction"));
        }

        var actions = input.Actions.Select(a => new AutomationAction(a.Kind, AutomationAction.SlotOf(a.Kind) == AutomationSlotKind.Favorite ? null : a.TargetId)).ToList();
        if (actions.Any(a => a.Slot != AutomationSlotKind.Favorite && a.TargetId is null))
        {
            return (null, _l.GetString("Automation_Error_Target"));
        }

        try
        {
            AutomationRule.ValidateActions(actions);
            resolved.Expression.Validate();
        }
        catch (ArgumentException)
        {
            return (null, _l.GetString("Automation_Error_Actions"));
        }

        var triggers = (input.AfterImport ? AutomationTriggers.AfterImport : AutomationTriggers.None) | (input.AfterScan ? AutomationTriggers.AfterScan : AutomationTriggers.None);
        return (new AutomationRuleDraft(input.Name.Trim(), resolved.Expression, actions)
        {
            Description = input.Description,
            Triggers = triggers,
            IsEnabled = input.IsEnabled,
        }, null);
    }

    /// <summary>Editor values of an existing rule (condition shown with current names).</summary>
    public async Task<RuleEditorInput?> GetEditorInputAsync(Guid ruleId)
    {
        var stored = await _automation.Store.GetRuleAsync(ruleId);
        if (stored?.Rule is not { } rule)
        {
            return null;
        }

        return new RuleEditorInput(rule.Name, rule.Description, SearchSyntax.Format(rule.Condition, ReferenceName),
            rule.Actions.Select(a => new ActionDraft(a.Kind, a.TargetId)).ToList(),
            rule.Triggers.HasFlag(AutomationTriggers.AfterImport), rule.Triggers.HasFlag(AutomationTriggers.AfterScan), rule.IsEnabled);
    }

    /// <returns>Null on success, otherwise the localized error (the editor stays open with the user's input).</returns>
    public async Task<string?> SaveRuleAsync(Guid? id, RuleEditorInput input)
    {
        var (draft, error) = await ValidateAsync(input);
        if (draft is null)
        {
            return error;
        }

        try
        {
            AutomationRule rule;
            if (id is { } existing)
            {
                var version = (await _automation.Store.GetRuleAsync(existing))?.Version ?? 0;
                rule = await _automation.UpdateRuleAsync(existing, version, draft);
            }
            else
            {
                rule = await _automation.CreateRuleAsync(draft);
            }

            await LoadRulesAsync();
            SelectedRule = Rules.FirstOrDefault(r => r.Id == rule.Id);
            Show(NoticeSeverity.Success, _l.Format(id is null ? "Automation_RuleCreated" : "Automation_RuleSaved", rule.Name));
            return null;
        }
        catch (ArgumentException)
        {
            return _l.GetString("Automation_Error_Actions");
        }
        catch (CatalogConflictException)
        {
            return _l.GetString("Automation_Error_Conflict");
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return ErrorText.Describe(ex, _l);
        }
    }

    public Task SetEnabledAsync(Guid ruleId, bool enabled) => RunAsync(async () =>
    {
        await _automation.SetEnabledAsync(ruleId, enabled);
        await LoadRulesAsync();
    });

    public Task MoveSelectedAsync(int delta) => SelectedRule is not { } row ? Task.CompletedTask : RunAsync(async () =>
    {
        await _automation.MoveRuleAsync(row.Id, delta);
        await LoadRulesAsync();
        SelectedRule = Rules.FirstOrDefault(r => r.Id == row.Id);
    });

    public Task DeleteSelectedAsync() => SelectedRule is not { } row ? Task.CompletedTask : RunAsync(async () =>
    {
        await _automation.DeleteRuleAsync(row.Id);
        SelectedRule = null;
        await LoadRulesAsync();
        Show(NoticeSeverity.Success, _l.Format("Automation_RuleDeleted", row.Name));
    });

    // ================================================================== dry run, run, cancel, undo

    /// <summary>Dry run of the selected rule (or every enabled rule when <paramref name="all"/>).</summary>
    public Task PreviewAsync(bool all) => (!all && SelectedRule is null) ? Task.CompletedTask : RunAsync(async () =>
    {
        var start = await _automation.PreviewAsync(all ? null : [SelectedRule!.Id]);
        if (Report(start) is { } run)
        {
            PreviewRunId = run.Id;
            HasPreview = true;
            CanApplyPreview = false;
            PreviewTitle = _l.GetString("Automation_PreviewRunning");
            PreviewSummary = string.Empty;
            PreviewNote = _l.GetString("Automation_PreviewNote");
            PreviewChanges.Clear();
            PreviewConflicts.Clear();
            HasMorePreview = false;
        }
    });

    /// <summary>Real run of the selected rule (or every enabled rule), without a dry run.</summary>
    public Task RunNowAsync(bool all) => (!all && SelectedRule is null) ? Task.CompletedTask : RunAsync(async () =>
        Report(await _automation.RunAsync(all ? null : [SelectedRule!.Id])));

    /// <summary>Real run of the rules of the shown dry run; refused when a rule changed since (the dry run must be repeated).</summary>
    public Task ApplyPreviewAsync() => PreviewRunId is not { } preview ? Task.CompletedTask : RunAsync(async () =>
    {
        try
        {
            if (Report(await _automation.RunAsync(null, preview)) is not null)
            {
                HasPreview = false;
                PreviewRunId = null;
            }
        }
        catch (AutomationPreviewOutdatedException)
        {
            Show(NoticeSeverity.Warning, _l.GetString("Automation_PreviewOutdated"));
        }
    });

    public Task CancelSelectedAsync() => SelectedRun is not { } row ? Task.CompletedTask : RunAsync(async () =>
    {
        await _automation.CancelAsync(row.Id);
        await LoadRunsAsync();
    });

    public Task RevertSelectedAsync() => SelectedRun is not { CanRevert: true } row ? Task.CompletedTask : RunAsync(async () =>
    {
        await _automation.RevertAsync(row.Id);
        IsBusy = true;
        BusyText = _l.GetString("Automation_Reverting");
        await LoadRunsAsync();
    });

    private AutomationRun? Report(AutomationStartResult start)
    {
        switch (start.Status)
        {
            case AutomationStartStatus.AlreadyRunning:
                Show(NoticeSeverity.Informational, _l.GetString("Automation_AlreadyRunning"));
                return null;
            case AutomationStartStatus.NothingToRun:
                Show(NoticeSeverity.Warning, _l.GetString("Automation_NothingToRun"));
                return null;
            default:
                IsBusy = true;
                BusyText = _l.GetString(start.Run!.Mode == AutomationRunMode.Preview ? "Automation_PreviewRunning" : "Automation_Running");
                Runs.Insert(0, ToRow(start.Run));
                HasNoRuns = false;
                return start.Run;
        }
    }

    /// <summary>Shows a finished dry run: counts by action, conflicts, and the first page of planned changes.</summary>
    public async Task ShowPreviewAsync(Guid runId)
    {
        var run = await _automation.Store.GetRunAsync(runId);
        if (run is null)
        {
            return;
        }

        PreviewRunId = run.Id;
        HasPreview = true;
        PreviewChanges.Clear();
        PreviewConflicts.Clear();
        _previewAfter = null;
        if (run.State != AutomationRunState.Completed)
        {
            PreviewTitle = _l.GetString(run.IsFinished ? "Automation_PreviewStopped" : "Automation_PreviewRunning");
            PreviewSummary = run.Error is { } e ? UntrustedText.ForDisplay(e, 200) : string.Empty;
            CanApplyPreview = false;
            return;
        }

        var byKind = await _automation.Store.CountChangesByKindAsync(run.Id);
        PreviewNote = _l.GetString(run.Mode == AutomationRunMode.Preview ? "Automation_PreviewNote" : "Automation_RunNote");
        PreviewTitle = run.Mode == AutomationRunMode.Preview
            ? _l.Format("Automation_PreviewTitle", N(run.Changes))
            : _l.Format("Automation_RunChangesTitle", N(run.Changes));
        var parts = new List<string> { _l.Format("Automation_PreviewMatched", N(run.ItemsMatched)) };
        parts.AddRange(byKind.OrderBy(k => k.Key).Select(k => _l.Format("Automation_PreviewByKind", ActionKindText(k.Key), N(k.Value))));
        parts.Add(_l.Format("Automation_PreviewSatisfied", N(run.Satisfied)));
        parts.Add(_l.Format("Automation_PreviewConflicts", N(run.Conflicts)));
        if (run.InvalidTargets > 0)
        {
            parts.Add(_l.Format("Automation_PreviewInvalid", N(run.InvalidTargets)));
        }

        PreviewSummary = string.Join(" · ", parts);
        var conflicts = await _automation.Store.ListConflictsAsync(run.Id, null, 50);
        foreach (var c in conflicts.Items)
        {
            PreviewConflicts.Add(new ConflictRow(c.ItemName ?? _l.GetString("Automation_ItemGone"), _l.Format("Automation_ConflictText",
                RuleName(c.WinnerRuleId, run), ActionText(c.WinnerKind, c.TargetName), RuleName(c.LoserRuleId, run), ActionText(c.LoserKind, c.TargetName))));
        }

        HasPreviewConflicts = PreviewConflicts.Count > 0;
        await LoadMorePreviewAsync();
        CanApplyPreview = run.Mode == AutomationRunMode.Preview && run.Changes > 0 && !IsBusy;
    }

    public async Task LoadMorePreviewAsync()
    {
        if (PreviewRunId is not { } runId || await _automation.Store.GetRunAsync(runId) is not { } run)
        {
            return;
        }

        var page = await _automation.Store.ListChangesAsync(runId, _previewAfter, PreviewPageSize);
        foreach (var change in page.Items)
        {
            PreviewChanges.Add(new ChangeRow(change.ItemName ?? _l.GetString("Automation_ItemGone"), ActionText(change.Kind, change.TargetName),
                RuleName(change.RuleId, run), ChangeStateText(change.State)));
        }

        _previewAfter = page.NextAfterSeq;
        HasMorePreview = page.NextAfterSeq is not null;
    }

    // ================================================================== watching and schedules

    public Task SetWatchingAsync(bool enabled) => RunAsync(async () =>
    {
        await _automation.Store.SetWatchingEnabledAsync(enabled);
        WatchingEnabled = enabled;
        UpdateWatchStatus();
        Show(NoticeSeverity.Success, _l.GetString(enabled ? "Automation_WatchEnabled" : "Automation_WatchDisabled"));
    });

    public Task SaveScheduleAsync(Guid? id, ScheduleInput input) => RunAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(input);
        var now = DateTimeOffset.UtcNow;
        var existing = id is { } key ? (await _automation.Store.ListSchedulesAsync()).FirstOrDefault(s => s.Id == key) : null;
        var schedule = new ScanSchedule
        {
            Id = existing?.Id ?? Guid.CreateVersion7(),
            Kind = input.Kind,
            IntervalMinutes = Math.Clamp(input.IntervalMinutes, ScanSchedule.MinIntervalMinutes, ScanSchedule.MaxIntervalMinutes),
            TimeOfDayMinutes = Math.Clamp(input.TimeOfDayMinutes, 0, 24 * 60 - 1),
            Days = input.Kind == ScanScheduleKind.Weekly && input.Days == ScheduleDays.None ? ScheduleDays.All : input.Days,
            SourceId = input.SourceId,
            IsEnabled = input.IsEnabled,
            CreatedUtc = existing?.CreatedUtc ?? now,
            ModifiedUtc = now,
            LastRunUtc = existing?.LastRunUtc,
            LastResult = existing?.LastResult,
        };
        await _automation.Store.SaveScheduleAsync(schedule);
        await LoadSchedulesAsync();
        Show(NoticeSeverity.Success, _l.GetString("Automation_ScheduleSaved"));
    });

    public Task ToggleScheduleAsync(Guid id, bool enabled) => RunAsync(async () =>
    {
        if ((await _automation.Store.ListSchedulesAsync()).FirstOrDefault(s => s.Id == id) is { } schedule)
        {
            await _automation.Store.SaveScheduleAsync(schedule with { IsEnabled = enabled, ModifiedUtc = DateTimeOffset.UtcNow });
            await LoadSchedulesAsync();
        }
    });

    public Task DeleteSelectedScheduleAsync() => SelectedSchedule is not { } row ? Task.CompletedTask : RunAsync(async () =>
    {
        await _automation.Store.DeleteScheduleAsync(row.Id);
        SelectedSchedule = null;
        await LoadSchedulesAsync();
    });

    public async Task<ScheduleInput?> GetScheduleInputAsync(Guid id) =>
        (await _automation.Store.ListSchedulesAsync()).FirstOrDefault(s => s.Id == id) is { } s
            ? new ScheduleInput(s.Kind, s.IntervalMinutes, s.TimeOfDayMinutes, s.Days, s.SourceId, s.IsEnabled)
            : null;

    // ================================================================== text

    private string? ReferenceName(SearchTerm term) => term.Field switch
    {
        SearchField.Tag => _tagNames.TryGetValue(term.Id ?? Guid.Empty, out var t) ? t : _l.GetString("Search_Deleted"),
        SearchField.Source => _sourceNames.TryGetValue(term.Id ?? Guid.Empty, out var s) ? s : _l.GetString("Search_Deleted"),
        _ => _collectionNames.TryGetValue(term.Id ?? Guid.Empty, out var c) ? c : _l.GetString("Search_Deleted"),
    };

    public string ActionKindText(AutomationActionKind kind) => _l.GetString("Automation_Action_" + kind);

    private string ActionText(AutomationActionKind kind, string? target) =>
        AutomationAction.SlotOf(kind) == AutomationSlotKind.Favorite ? ActionKindText(kind) : _l.Format("Automation_ActionWithTarget", ActionKindText(kind), target ?? _l.GetString("Search_Deleted"));

    private string ActionsText(IReadOnlyList<AutomationAction> actions) => string.Join(", ", actions.Select(a =>
        ActionText(a.Kind, a.TargetId is { } id ? (a.Slot == AutomationSlotKind.Tag ? _tagNames.GetValueOrDefault(id) : _collectionNames.GetValueOrDefault(id)) ?? a.TargetName : null)));

    private string TriggersText(AutomationTriggers triggers)
    {
        var parts = new List<string> { _l.GetString("Automation_TriggerManual") };
        if (triggers.HasFlag(AutomationTriggers.AfterImport))
        {
            parts.Add(_l.GetString("Automation_TriggerImport"));
        }

        if (triggers.HasFlag(AutomationTriggers.AfterScan))
        {
            parts.Add(_l.GetString("Automation_TriggerScan"));
        }

        return string.Join(", ", parts);
    }

    private string RuleName(Guid id, AutomationRun run) =>
        run.Rules.FirstOrDefault(r => r.Id == id)?.Name ?? _ruleNames.GetValueOrDefault(id) ?? _l.GetString("Search_Deleted");

    private string ChangeStateText(AutomationChangeState state) => _l.GetString("Automation_ChangeState_" + state);

    private RunRow ToRow(AutomationRun run)
    {
        var title = string.Join(", ", run.Rules.Select(r => r.Name));
        var when = (run.FinishedUtc ?? run.StartedUtc ?? run.CreatedUtc).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var detail = _l.Format("Automation_RunDetail", _l.GetString("Automation_Mode_" + run.Mode), _l.GetString("Automation_Trigger_" + run.Trigger), when);
        var result = run.Mode == AutomationRunMode.Preview ? PreviewResultText(run) : RunResultText(run);
        if (run.Mode == AutomationRunMode.Apply && run.RevertState != AutomationRevertState.None)
        {
            result += " · " + RevertResultText(run);
        }

        return new RunRow(run.Id, title, detail, result, run.CanRevert && run.RevertState != AutomationRevertState.Reverting, run.Mode == AutomationRunMode.Preview, !run.IsFinished, run.Mode);
    }

    private string PreviewResultText(AutomationRun run) => run.State switch
    {
        AutomationRunState.Completed => _l.Format("Automation_PreviewResult", N(run.Changes), N(run.Conflicts)),
        _ => _l.GetString("Automation_State_" + run.State),
    };

    private string RunResultText(AutomationRun run)
    {
        if (run.State is not (AutomationRunState.Completed or AutomationRunState.Cancelled or AutomationRunState.Failed))
        {
            return _l.GetString("Automation_State_" + run.State);
        }

        var text = _l.Format("Automation_RunResult", _l.GetString("Automation_State_" + run.State), N(run.Changes), N(run.Conflicts), N(run.Stale));
        if (run.MatchesPreview == false)
        {
            text += " · " + _l.GetString("Automation_DiffersFromPreview");
        }

        return text;
    }

    private string RevertResultText(AutomationRun run) => run.RevertState switch
    {
        AutomationRevertState.Reverting => _l.GetString("Automation_Reverting"),
        AutomationRevertState.Reverted => _l.Format("Automation_Reverted", N(run.Reverted)),
        AutomationRevertState.Partial => _l.Format("Automation_RevertedPartly", N(run.Reverted), N(run.KeptChanged), N(run.KeptGone)),
        _ => string.Empty,
    };

    private string ScheduleText(ScanSchedule s)
    {
        var target = s.SourceId is { } id ? _sourceNames.GetValueOrDefault(id) ?? _l.GetString("Search_Deleted") : _l.GetString("Automation_AllFolders");
        var time = new DateTime(2000, 1, 1).AddMinutes(s.TimeOfDayMinutes).ToString("t", CultureInfo.CurrentCulture);
        var when = s.Kind switch
        {
            ScanScheduleKind.Interval => s.IntervalMinutes % 60 == 0
                ? _l.Format("Automation_ScheduleEveryHours", N(s.IntervalMinutes / 60))
                : _l.Format("Automation_ScheduleEveryMinutes", N(s.IntervalMinutes)),
            ScanScheduleKind.Daily => _l.Format("Automation_ScheduleDaily", time),
            ScanScheduleKind.Weekly => _l.Format("Automation_ScheduleWeekly", DaysText(s.Days), time),
            _ => _l.GetString("Automation_ScheduleStartup"),
        };
        return _l.Format("Automation_ScheduleText", when, target);
    }

    private static string DaysText(ScheduleDays days)
    {
        var names = CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames;
        var order = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        return string.Join(" ", order.Where(d => (days & (ScheduleDays)(1 << (int)d)) != 0).Select(d => names[(int)d]));
    }

    private string ScheduleLastText(ScanSchedule s)
    {
        var next = ScheduleCalculator.NextDue(s, DateTimeOffset.UtcNow, TimeZoneInfo.Local);
        var parts = new List<string>
        {
            _l.GetString(s.IsEnabled ? "Automation_RuleEnabled" : "Automation_RuleDisabled"),
            s.LastRunUtc is { } last ? _l.Format("Automation_ScheduleLast", last.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)) : _l.GetString("Automation_ScheduleNever"),
        };
        if (next is { } due)
        {
            parts.Add(_l.Format("Automation_ScheduleNext", due.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
        }

        if (s.LastResult is { } result && ParseResult(result) is { } counts)
        {
            parts.Add(_l.Format("Automation_ScheduleResult", N(counts.Queued), N(counts.Offline), N(counts.Paused)));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>Reads "queued:1;offline:0;paused:0;missing:0".</summary>
    private static (long Queued, long Offline, long Paused)? ParseResult(string text)
    {
        var values = text.Split(';').Select(p => p.Split(':')).Where(p => p.Length == 2).ToDictionary(p => p[0], p => long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0);
        return values.Count == 0 ? null : (values.GetValueOrDefault("queued"), values.GetValueOrDefault("offline"), values.GetValueOrDefault("paused"));
    }

    private static string N(long value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private async Task RunAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }

    private static bool IsExpected(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Data.Common.DbException
            or CatalogNotFoundException or CatalogConflictException or OperationCanceledException;
}
