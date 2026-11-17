using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using System.Text;
using ArchiveX.App.Services;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>Background Tasks: queued, running, paused, interrupted, failed and finished jobs, with the actions valid for each.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The event pump is detached and disposed by the page (Detach) when it is navigated away from; transient view models are not disposed by the container.")]
public sealed partial class BackgroundTasksViewModel : ObservableObject
{
    public const int FilterActive = 0;
    public const int FilterAttention = 1;
    public const int FilterFinished = 2;
    public const int FilterAll = 3;

    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _store;
    private readonly ILocalizer _l;
    private readonly ILogger<BackgroundTasksViewModel> _logger;
    private readonly JobEventPump _pump;

    public BackgroundTasksViewModel(IJobScheduler scheduler, IJobStore store, IUiDispatcher dispatcher, ILocalizer localizer, ILogger<BackgroundTasksViewModel> logger)
    {
        _scheduler = scheduler;
        _store = store;
        _l = localizer;
        _logger = logger;
        _pump = new JobEventPump(scheduler, dispatcher, OnLive, LoadAsync);
    }

    public ObservableCollection<JobRow> Jobs { get; } = [];

    [ObservableProperty]
    public partial int Filter { get; set; }

    [ObservableProperty]
    public partial JobRow? Selected { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string CountsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnFilterChanged(int value) => _ = LoadAsync();

    public void Attach() => _pump.Attach();

    public void Detach() => _pump.Dispose();

    public async Task LoadAsync()
    {
        try
        {
            JobState[] states = Filter switch
            {
                FilterActive => [JobState.Running, JobState.Pending, JobState.Paused, JobState.Interrupted],
                FilterAttention => [JobState.Failed, JobState.Interrupted],
                FilterFinished => [JobState.Completed, JobState.Cancelled, JobState.Failed],
                _ => [],
            };
            var jobs = await _store.ListAsync(new JobListQuery { States = states, ExcludeAcknowledged = Filter == FilterAttention, Limit = 300 });
            var selectedId = Selected?.Id;
            var byId = Jobs.ToDictionary(j => j.Id);
            Jobs.Clear();
            foreach (var job in jobs)
            {
                var live = _scheduler.GetLiveProgress(job.Id);
                if (byId.TryGetValue(job.Id, out var row))
                {
                    row.Update(job, _scheduler.GetTraits(job.Kind), live);
                }
                else
                {
                    row = new JobRow(job, _scheduler.GetTraits(job.Kind), live, _l);
                }

                Jobs.Add(row);
            }

            IsEmpty = Jobs.Count == 0;
            Selected = Jobs.FirstOrDefault(j => j.Id == selectedId);
            var c = await _store.CountAsync();
            CountsText = _l.Format("Tasks_Counts", c.Running, c.Pending, c.Paused, c.Interrupted, c.Failed);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public Task PauseAsync(JobRow row) => ActAsync(() => _scheduler.PauseAsync(row.Id));

    public Task ResumeAsync(JobRow row) => ActAsync(() => _scheduler.ResumeAsync(row.Id));

    public Task CancelAsync(JobRow row) => ActAsync(() => _scheduler.CancelAsync(row.Id));

    public Task RetryAsync(JobRow row) => ActAsync(() => _scheduler.RetryAsync(row.Id));

    public Task DismissAsync(JobRow row) => ActAsync(() => _scheduler.AcknowledgeAsync(row.Id));

    /// <summary>Technical details for the details dialog: state, reason, timestamps and the structured error history.</summary>
    public async Task<string> DescribeAsync(JobRow row)
    {
        var culture = CultureInfo.CurrentCulture;
        var job = await _store.GetAsync(row.Id) ?? row.Job;
        var sb = new StringBuilder();
        sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailState")}: {ReliabilityText.State(job.State, _l)}");
        sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailPriority")}: {_l.GetString("JobPriority_" + job.Priority)}");
        sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailAttempts")}: {job.Attempt} / {job.MaxAttempts}");
        sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailCreated")}: {ReliabilityText.Time(job.CreatedUtc, culture)}");
        if (job.StartedUtc is { } started)
        {
            sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailStarted")}: {ReliabilityText.Time(started, culture)}");
        }

        if (job.FinishedUtc is { } finished)
        {
            sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailFinished")}: {ReliabilityText.Time(finished, culture)}");
        }

        if (!string.IsNullOrWhiteSpace(job.StateReason))
        {
            sb.AppendLine(culture, $"{_l.GetString("Tasks_DetailReason")}: {job.StateReason}");
        }

        var errors = await _store.GetErrorsAsync(job.Id, 50);
        if (errors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(_l.GetString("Tasks_DetailErrors"));
            foreach (var e in errors)
            {
                var severity = _l.GetString("JobErrorSeverity_" + e.Severity);
                sb.AppendLine(culture, $"• {ReliabilityText.Time(e.OccurredUtc, culture)} [{severity}] {e.Code}: {e.Message}");
                if (e.Target is { } target)
                {
                    sb.AppendLine(culture, $"   {target}");
                }
            }
        }

        return sb.ToString();
    }

    private void OnLive(JobChangedEventArgs e)
    {
        var row = Jobs.FirstOrDefault(j => j.Id == e.Job.Id);
        row?.UpdateProgress(e.LiveProgress);
    }

    private async Task ActAsync(Func<Task<bool>> action)
    {
        try
        {
            if (!await action())
            {
                Show(NoticeSeverity.Informational, _l.GetString("Tasks_ActionNotApplicable"));
            }

            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "Job action failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
