using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

// Phase 19 (ADR-143 … ADR-148): the UI side of plan → preview → approve → execute → verify → record. Nothing here changes a file:
// the view models only plan, show, approve and observe; the job does the work.

/// <summary>Localized names for file-operation values (every enum value has a resource; LocalizationResourceTests checks).</summary>
public static class FileOperationText
{
    public static string Kind(FileOperationKind kind, ILocalizer l) => l.GetString("FileOp_Kind_" + kind);

    public static string Action(OperationItemAction action, ILocalizer l) => l.GetString("FileOp_Action_" + action);

    public static string Outcome(OperationItemOutcome outcome, ILocalizer l) => l.GetString("FileOp_Outcome_" + outcome);

    public static string Issue(OperationIssue issue, ILocalizer l) => l.GetString("FileOp_Issue_" + issue);

    public static string Problem(PlanProblem problem, ILocalizer l) => l.GetString("FileOp_Problem_" + problem);

    /// <summary>"82 done, 3 skipped, 1 failed, 4 not started" — every non-zero count, so a partial result is never shown as success.</summary>
    public static string Counts(OperationCounts c, bool jobEnded, ILocalizer l)
    {
        var parts = new List<string>();
        void Add(int n, string key)
        {
            if (n > 0)
            {
                parts.Add(l.Format(key, n.ToString("N0", CultureInfo.CurrentCulture)));
            }
        }

        Add(c.Succeeded, "FileOp_Count_Succeeded");
        Add(c.Skipped, "FileOp_Count_Skipped");
        Add(c.Failed, "FileOp_Count_Failed");
        Add(c.SourceKept, "FileOp_Count_SourceKept");
        Add(c.Blocked, "FileOp_Count_Blocked");
        Add(c.RolledBack, "FileOp_Count_RolledBack");
        Add(c.NotStarted + (jobEnded ? c.Unfinished : 0), "FileOp_Count_NotStarted");
        Add(jobEnded ? 0 : c.Unfinished, "FileOp_Count_Remaining");
        return parts.Count == 0 ? l.GetString("FileOp_Count_None") : string.Join(", ", parts);
    }
}

/// <summary>One row of a preview or a result list.</summary>
public sealed record FileOperationRowView(string Name, string Action, string Detail, bool IsProblem)
{
    public string AutomationName => Name + ", " + Action + ", " + Detail;
}

/// <summary>What the preview dialog shows for a stored plan: consequences in words, counts, the first rows, and the button text.</summary>
public sealed class FileOperationPreview
{
    public const int MaxRows = 300;

    public FileOperationPreview(FileOperationPlan plan, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(l);
        Plan = plan;
        Summary = PlanSummary.Of(plan);
        var n = Summary.WillRun.ToString("N0", CultureInfo.CurrentCulture);
        var destination = plan.Destination ?? string.Empty;
        Title = plan.Kind switch
        {
            FileOperationKind.Copy => l.Format("FileOp_PreviewTitle_Copy", n),
            FileOperationKind.Move => l.Format("FileOp_PreviewTitle_Move", n),
            _ => l.Format("FileOp_PreviewTitle_Recycle", n),
        };
        PrimaryText = plan.Kind switch
        {
            FileOperationKind.Copy => l.Format("FileOp_Approve_Copy", n),
            FileOperationKind.Move => l.Format("FileOp_Approve_Move", n),
            _ => l.Format("FileOp_Approve_Recycle", n),
        };

        var lines = new List<string>();
        if (plan.Destination is not null)
        {
            lines.Add(l.Format("FileOp_Preview_Destination", destination));
        }

        lines.Add(plan.Kind switch
        {
            FileOperationKind.Copy => l.GetString(plan.DestinationSourceId is null ? "FileOp_Preview_CopyOutside" : "FileOp_Preview_CopyInside"),
            FileOperationKind.Move => l.GetString("FileOp_Preview_Move"),
            _ => l.GetString("FileOp_Preview_Recycle"),
        });
        if (Summary.Renames > 0)
        {
            lines.Add(l.Format("FileOp_Preview_Renames", Summary.Renames.ToString("N0", CultureInfo.CurrentCulture)));
        }

        if (Summary.CrossVolumeMoves > 0)
        {
            lines.Add(l.Format("FileOp_Preview_CrossVolume", Summary.CrossVolumeMoves.ToString("N0", CultureInfo.CurrentCulture)));
        }

        var kept = plan.Items.Count(i => i.Action != OperationItemAction.Skip && i.Issue == OperationIssue.NoRecycleBin);
        if (kept > 0)
        {
            lines.Add(l.Format("FileOp_Preview_NoRecycleBin", kept.ToString("N0", CultureInfo.CurrentCulture)));
        }

        if (Summary.BytesPlanned > 0)
        {
            lines.Add(l.Format("FileOp_Preview_Bytes", ReliabilityText.Bytes(Summary.BytesPlanned)));
        }

        if (Summary.Renamed > 0)
        {
            lines.Add(l.Format("FileOp_Preview_Renamed", Summary.Renamed.ToString("N0", CultureInfo.CurrentCulture)));
        }

        foreach (var (issue, count) in plan.Items.Where(i => i.Action == OperationItemAction.Skip).GroupBy(i => i.Issue).Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2))
        {
            lines.Add(l.Format("FileOp_Preview_SkippedBecause", count.ToString("N0", CultureInfo.CurrentCulture), FileOperationText.Issue(issue, l)));
        }

        lines.Add(l.GetString("FileOp_Preview_NeverOverwrite"));
        lines.Add(l.GetString(plan.Kind == FileOperationKind.Copy ? "FileOp_Preview_UndoCopy" : "FileOp_Preview_UndoMove"));
        Lines = lines;
        Rows = plan.Items.OrderBy(i => i.Action == OperationItemAction.Skip ? 0 : 1).ThenBy(i => i.Seq).Take(MaxRows)
            .Select(i => new FileOperationRowView(i.DisplayName, FileOperationText.Action(i.Action, l),
                i.Action == OperationItemAction.Skip || i.Issue != OperationIssue.None ? FileOperationText.Issue(i.Issue, l) : i.DestinationPath ?? i.SourcePath ?? string.Empty,
                i.Action == OperationItemAction.Skip))
            .ToList();
        MoreRowsText = plan.Items.Count > MaxRows ? l.Format("FileOp_Preview_MoreRows", (plan.Items.Count - MaxRows).ToString("N0", CultureInfo.CurrentCulture)) : string.Empty;
        HasConflicts = plan.Policy == ConflictPolicy.Skip && plan.Items.Any(i => i.Issue is OperationIssue.DestinationExists or OperationIssue.DuplicateTargetInBatch);
        CountsText = l.Format("FileOp_Preview_Counts", Summary.Total.ToString("N0", CultureInfo.CurrentCulture), n,
            Summary.Skipped.ToString("N0", CultureInfo.CurrentCulture));
    }

    public FileOperationPlan Plan { get; }

    public PlanSummary Summary { get; }

    public string Title { get; }

    public string PrimaryText { get; }

    public string CountsText { get; }

    public IReadOnlyList<string> Lines { get; }

    public IReadOnlyList<FileOperationRowView> Rows { get; }

    public string MoreRowsText { get; }

    /// <summary>Conflicts were skipped; offering "Keep both" (rename) is the alternative. Replacing is never offered.</summary>
    public bool HasConflicts { get; }

    public bool CanApprove => Summary.WillRun > 0;
}

/// <summary>The outcome of asking for a plan: a preview, or the localized reason the request cannot be planned at all.</summary>
public sealed record PlanAttempt(FileOperationPreview? Preview, string? Error);

/// <summary>Plans, approves and discards file operations for pages (Library, Duplicates) and compares two items.</summary>
public sealed class FileOperationLauncher
{
    private readonly IFileOperationService _service;
    private readonly FileComparisonService _comparison;
    private readonly ILocalizer _l;
    private readonly IAnnouncer _announcer;
    private readonly ILogger<FileOperationLauncher> _logger;

    public FileOperationLauncher(IFileOperationService service, FileComparisonService comparison, ILocalizer localizer, IAnnouncer announcer, ILogger<FileOperationLauncher> logger)
    {
        _service = service;
        _comparison = comparison;
        _l = localizer;
        _announcer = announcer;
        _logger = logger;
    }

    public Task<PlanAttempt> PlanTransferAsync(FileOperationKind kind, IReadOnlyList<Guid> itemIds, string destination, ConflictPolicy policy) =>
        PlanAsync(new FileOperationRequest(kind, itemIds.Select(i => new OperationTarget(i)).ToList()) { Destination = destination, Policy = policy });

    public Task<PlanAttempt> PlanRecycleAsync(IReadOnlyList<OperationTarget> copies) =>
        PlanAsync(new FileOperationRequest(FileOperationKind.Recycle, copies));

    /// <summary>The user chose "Keep both" for the conflicts of <paramref name="preview"/>: the old plan is discarded, a new one is made.</summary>
    public async Task<PlanAttempt> ReplanKeepingBothAsync(FileOperationPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        await DiscardAsync(preview).ConfigureAwait(true);
        return await PlanAsync(new FileOperationRequest(preview.Plan.Kind, preview.Plan.Items.Select(i => new OperationTarget(i.ItemId ?? Guid.Empty, i.LocationId)).ToList())
        {
            Destination = preview.Plan.Destination,
            Policy = ConflictPolicy.KeepBoth,
        }).ConfigureAwait(true);
    }

    /// <summary>Approves exactly the previewed rows. Returns a localized status line, or null with <paramref name="error"/> set.</summary>
    public async Task<(bool Started, string Message)> ApproveAsync(FileOperationPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        try
        {
            await _service.ApproveAsync(preview.Plan.Id).ConfigureAwait(true);
            var message = _l.Format("FileOp_Started", FileOperationText.Kind(preview.Plan.Kind, _l), preview.Summary.WillRun.ToString("N0", CultureInfo.CurrentCulture));
            _announcer.Announce(message, AnnouncementKind.Status, "file-operation");
            return (true, message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbException or IOException)
        {
            _logger.LogWarning(ex, "Approving file operation {Operation} failed", preview.Plan.Id);
            return (false, ErrorText.Describe(ex, _l));
        }
    }

    public async Task DiscardAsync(FileOperationPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        try
        {
            await _service.DiscardAsync(preview.Plan.Id).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is DbException or IOException)
        {
            _logger.LogWarning(ex, "Discarding file operation plan {Operation} failed (it stays unapproved and never runs)", preview.Plan.Id);
        }
    }

    public async Task<(IReadOnlyList<ComparisonRowView> Rows, string Verdict, bool Identical)?> CompareAsync(Guid first, Guid second)
    {
        try
        {
            var result = await _comparison.CompareAsync(first, second).ConfigureAwait(true);
            var rows = ComparisonRowView.From(result, _l);
            var verdict = _l.GetString("FileOp_Compare_" + result.Content);
            _announcer.Announce(verdict, AnnouncementKind.Status, "compare");
            return (rows, verdict, result.Content == ContentVerdict.Identical);
        }
        catch (Exception ex) when (ex is CatalogException or IOException or UnauthorizedAccessException or DbException)
        {
            _logger.LogWarning(ex, "Comparing two items failed");
            return null;
        }
    }

    private async Task<PlanAttempt> PlanAsync(FileOperationRequest request)
    {
        try
        {
            var plan = await _service.PlanAsync(request).ConfigureAwait(true);
            var preview = new FileOperationPreview(plan, _l);
            _announcer.Announce(preview.CountsText, AnnouncementKind.Status, "file-operation");
            return new PlanAttempt(preview, null);
        }
        catch (FileOperationPlanException ex)
        {
            return new PlanAttempt(null, FileOperationText.Problem(ex.Problem, _l));
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Planning a file operation failed");
            return new PlanAttempt(null, ErrorText.Describe(ex, _l));
        }
    }
}

/// <summary>One line of the comparison table.</summary>
public sealed record ComparisonRowView(string Field, string First, string Second, bool Differs)
{
    public string AutomationName => Field + ": " + First + " | " + Second;

    public static IReadOnlyList<ComparisonRowView> From(ComparisonResult r, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(r);
        var culture = CultureInfo.CurrentCulture;
        string Time(DateTimeOffset? t) => t is { } v ? ReliabilityText.Time(v, culture) : l.GetString("FileOp_Compare_Unknown");
        string List(IReadOnlyList<string> values) => values.Count == 0 ? l.GetString("FileOp_Compare_None") : string.Join(", ", values);
        string Bool(bool b) => l.GetString(b ? "FileOp_Compare_Yes" : "FileOp_Compare_No");
        ComparisonRowView Row(string key, string a, string b) => new(l.GetString(key), a, b, !string.Equals(a, b, StringComparison.Ordinal));
        return
        [
            Row("FileOp_Field_Name", r.First.Name, r.Second.Name),
            Row("FileOp_Field_Size", ReliabilityText.Bytes(r.First.SizeBytes), ReliabilityText.Bytes(r.Second.SizeBytes)),
            Row("FileOp_Field_Modified", Time(r.First.LastWriteUtc), Time(r.Second.LastWriteUtc)),
            Row("FileOp_Field_Type", r.First.Extension, r.Second.Extension),
            Row("FileOp_Field_Storage", l.GetString("FileOp_Presence_" + r.First.Storage), l.GetString("FileOp_Presence_" + r.Second.Storage)),
            Row("FileOp_Field_Availability", l.GetString("Availability_" + r.First.Availability), l.GetString("Availability_" + r.Second.Availability)),
            Row("FileOp_Field_Favorite", Bool(r.First.IsFavorite), Bool(r.Second.IsFavorite)),
            Row("FileOp_Field_Tags", List(r.First.Tags), List(r.Second.Tags)),
            Row("FileOp_Field_Collections", List(r.First.Collections), List(r.Second.Collections)),
            Row("FileOp_Field_Paths", List(r.First.Paths), List(r.Second.Paths)),
            Row("FileOp_Field_Hash", r.FirstHash ?? l.GetString("FileOp_Compare_NotRead"), r.SecondHash ?? l.GetString("FileOp_Compare_NotRead")),
        ];
    }
}

/// <summary>One operation on the Operations page.</summary>
public sealed partial class FileOperationRow : ObservableObject
{
    public FileOperationRow(Guid id) => Id = id;

    public Guid Id { get; }

    public Guid? JobId { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string When { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CountsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double Progress { get; set; }

    [ObservableProperty]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial bool CanResume { get; set; }

    [ObservableProperty]
    public partial bool CanRollBack { get; set; }

    [ObservableProperty]
    public partial bool CanPause { get; set; }

    [ObservableProperty]
    public partial bool CanCancel { get; set; }

    [ObservableProperty]
    public partial bool NeedsAttention { get; set; }

    public string AutomationName => Title + ", " + StatusText + ", " + CountsText;

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(AutomationName));

    partial void OnCountsTextChanged(string value) => OnPropertyChanged(nameof(AutomationName));
}

/// <summary>
/// Operations page: every file operation with its state and counts; resume or roll back an unfinished one; pause or cancel a
/// running one; the per-file results of the selected one. Live progress comes from the job engine.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The event pump is disposed by the page (Detach) when it is navigated away from.")]
public sealed partial class FileOperationsViewModel : ObservableObject
{
    private const int DetailRows = 1000;

    private readonly IFileOperationService _service;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly ILocalizer _l;
    private readonly IAnnouncer _announcer;
    private readonly ILogger<FileOperationsViewModel> _logger;
    private readonly JobEventPump _pump;
    private readonly Dictionary<Guid, string> _lastStatus = [];

    public FileOperationsViewModel(IFileOperationService service, IJobScheduler scheduler, IJobStore jobs, IUiDispatcher dispatcher, ILocalizer localizer,
        IAnnouncer announcer, ILogger<FileOperationsViewModel> logger)
    {
        _service = service;
        _scheduler = scheduler;
        _jobs = jobs;
        _l = localizer;
        _announcer = announcer;
        _logger = logger;
        _pump = new JobEventPump(scheduler, dispatcher, OnLive, LoadAsync);
    }

    public ObservableCollection<FileOperationRow> Operations { get; } = [];

    public ObservableCollection<FileOperationRowView> Details { get; } = [];

    [ObservableProperty]
    public partial FileOperationRow? Selected { get; set; }

    [ObservableProperty]
    public partial string DetailsTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    public void Attach() => _pump.Attach();

    public void Detach() => _pump.Dispose();

    public async Task LoadAsync()
    {
        try
        {
            var list = await _service.ListAsync(200);
            var rows = new List<FileOperationRow>(list.Count);
            foreach (var op in list)
            {
                var job = op.JobId is { } j ? await _jobs.GetAsync(j) : null;
                var row = Operations.FirstOrDefault(r => r.Id == op.Id) ?? new FileOperationRow(op.Id);
                Fill(row, op, job);
                rows.Add(row);
                if (_lastStatus.TryGetValue(op.Id, out var before) && before != row.StatusText && op.State == FileOperationState.Finished)
                {
                    _announcer.Announce(_l.Format("FileOp_Announce_Finished", row.Title, row.CountsText),
                        op.Counts.IsCompleteSuccess ? AnnouncementKind.Status : AnnouncementKind.Important, "file-operation");
                }

                _lastStatus[op.Id] = row.StatusText;
            }

            Operations.Clear();
            foreach (var row in rows)
            {
                Operations.Add(row);
            }

            IsEmpty = Operations.Count == 0;
            if (Selected is { } selected && Operations.FirstOrDefault(r => r.Id == selected.Id) is { } again)
            {
                Selected = again;
                await LoadDetailsAsync(again);
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public async Task LoadDetailsAsync(FileOperationRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        Selected = row;
        DetailsTitle = _l.Format("FileOp_DetailsTitle", row.Title);
        Details.Clear();
        var items = await _service.GetItemsAsync(row.Id, -1, DetailRows);
        foreach (var i in items.OrderBy(i => i.Outcome is OperationItemOutcome.Succeeded or OperationItemOutcome.None ? 1 : 0).ThenBy(i => i.Seq))
        {
            var issue = i.Outcome is OperationItemOutcome.Skipped or OperationItemOutcome.Failed or OperationItemOutcome.Blocked or OperationItemOutcome.SourceKept
                ? i.OutcomeIssue : i.Outcome == OperationItemOutcome.None && i.Action == OperationItemAction.Skip ? i.Issue : OperationIssue.None;
            var detail = issue != OperationIssue.None ? FileOperationText.Issue(issue, _l) + (i.Detail is { Length: > 0 } d ? " — " + d : string.Empty)
                : i.DestinationPath ?? i.SourcePath ?? string.Empty;
            Details.Add(new FileOperationRowView(i.DisplayName,
                i.Outcome == OperationItemOutcome.None ? FileOperationText.Action(i.Action, _l) : FileOperationText.Outcome(i.Outcome, _l), detail,
                i.Outcome is OperationItemOutcome.Failed or OperationItemOutcome.Blocked or OperationItemOutcome.SourceKept));
        }
    }

    public Task ResumeAsync(FileOperationRow row) => RunAsync(row, () => _service.ResumeAsync(row.Id), "FileOp_Resumed");

    /// <summary>The page confirms first: a roll-back removes ArchiveX's own copies and renames moved files back (ADR-146).</summary>
    public Task RollBackAsync(FileOperationRow row) => RunAsync(row, () => _service.RollBackAsync(row.Id), "FileOp_RollingBack");

    public Task PauseAsync(FileOperationRow row) => row.JobId is { } j ? RunAsync(row, () => _scheduler.PauseAsync(j), "FileOp_Pausing") : Task.CompletedTask;

    public Task CancelAsync(FileOperationRow row) => row.JobId is { } j ? RunAsync(row, () => _scheduler.CancelAsync(j), "FileOp_Cancelling") : Task.CompletedTask;

    private async Task RunAsync(FileOperationRow row, Func<Task<bool>> action, string messageKey)
    {
        try
        {
            if (await action())
            {
                var message = _l.Format(messageKey, row.Title);
                Show(NoticeSeverity.Informational, message);
                _announcer.Announce(message, AnnouncementKind.Status, "file-operation");
            }

            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "File operation command failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private void Fill(FileOperationRow row, FileOperationRecord op, JobRecord? job)
    {
        var culture = CultureInfo.CurrentCulture;
        row.JobId = op.JobId;
        row.Title = op.Destination is { } d
            ? _l.Format("FileOp_RowTitle", FileOperationText.Kind(op.Kind, _l), op.ItemCount.ToString("N0", culture), d)
            : _l.Format("FileOp_RowTitleNoDestination", FileOperationText.Kind(op.Kind, _l), op.ItemCount.ToString("N0", culture));
        row.When = ReliabilityText.Time(op.ApprovedUtc ?? op.CreatedUtc, culture);
        var jobEnded = job is null || JobTransitions.IsTerminal(job.State);
        row.CountsText = FileOperationText.Counts(op.Counts, jobEnded && op.State == FileOperationState.Finished || job?.State is JobState.Failed or JobState.Cancelled, _l);
        var unfinished = op.State == FileOperationState.Approved && op.Counts.Unfinished > 0;
        row.IsRunning = job?.State is JobState.Running or JobState.Pending;
        row.CanPause = job?.State is JobState.Running or JobState.Pending && !job.PauseRequested;
        row.CanCancel = job is not null && JobTransitions.CanCancel(job.State) && !job.CancelRequested;
        row.CanResume = unfinished && !op.RollbackRequested && job?.State is JobState.Paused or JobState.Interrupted or JobState.Failed or JobState.Cancelled;
        row.CanRollBack = unfinished && job?.State is not (JobState.Running or JobState.Pending);
        row.NeedsAttention = op.Counts.Failed + op.Counts.Blocked + op.Counts.SourceKept > 0 || job?.State is JobState.Interrupted or JobState.Failed;
        row.Progress = op.ItemCount == 0 ? 0 : 100.0 * (op.Counts.Total - op.Counts.Unfinished) / op.ItemCount;
        row.StatusText = op.State switch
        {
            FileOperationState.Finished when op.Counts.IsCompleteSuccess => _l.GetString("FileOp_Status_Completed"),
            FileOperationState.Finished when op.RollbackRequested => _l.GetString("FileOp_Status_RolledBack"),
            FileOperationState.Finished => _l.GetString("FileOp_Status_Partial"),
            FileOperationState.Planned => _l.GetString("FileOp_Status_Planned"),
            _ when op.RollbackRequested && job?.State is JobState.Running or JobState.Pending => _l.GetString("FileOp_Status_RollingBack"),
            _ => job is null ? _l.GetString("FileOp_Status_Planned") : ReliabilityText.State(job.State, _l),
        };
    }

    private void OnLive(JobChangedEventArgs e)
    {
        if (e.LiveProgress is { } p && Operations.FirstOrDefault(r => r.JobId == e.Job.Id) is { } row && p.ItemsTotal is > 0)
        {
            row.Progress = Math.Clamp(100.0 * p.ItemsDone / p.ItemsTotal.Value, 0, 100);
            row.IsRunning = e.Job.State == JobState.Running;
        }
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
