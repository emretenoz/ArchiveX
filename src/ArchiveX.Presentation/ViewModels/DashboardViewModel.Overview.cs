using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Phase 11 Dashboard overview: background tasks, storage integrity, the latest verified backup and a first-run "Get started"
/// card. Every line comes from a recorded fact (job store, integrity records, backup inventory); when a fact is not known the
/// text says so instead of showing a number.
/// </summary>
public sealed partial class DashboardViewModel
{
    [ObservableProperty]
    public partial string JobsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool JobsNeedAttention { get; set; }

    [ObservableProperty]
    public partial string IntegrityText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DatabaseCheckText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial HealthStatus IntegrityStatus { get; set; }

    [ObservableProperty]
    public partial string BackupText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasNoBackup { get; set; }

    /// <summary>First run (empty library or no folder yet) and not hidden by the user.</summary>
    [ObservableProperty]
    public partial bool ShowGettingStarted { get; set; }

    private async Task LoadOverviewAsync(long itemCount)
    {
        var culture = CultureInfo.CurrentCulture;
        ShowGettingStarted = _settings.Current.ShowGettingStarted && (itemCount == 0 || SourceLines.Count == 0);

        try
        {
            var active = await _jobs.ListAsync(new JobListQuery { States = [JobState.Running, JobState.Pending, JobState.Paused], Limit = 1000 });
            var attention = await _jobs.ListAsync(new JobListQuery { States = [JobState.Failed, JobState.Interrupted], ExcludeAcknowledged = true, Limit = 1000 });
            var running = active.Count(j => j.State == JobState.Running);
            var waiting = active.Count - running;
            JobsText = active.Count == 0
                ? _localizer.GetString("Dashboard_JobsIdle")
                : _localizer.Format("Dashboard_JobsSummary", running.ToString("N0", culture), waiting.ToString("N0", culture));
            JobsNeedAttention = attention.Count > 0;
            if (JobsNeedAttention)
            {
                JobsText += Environment.NewLine + _localizer.Format("Dashboard_JobsAttention", attention.Count.ToString("N0", culture));
            }
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "Dashboard: background task overview failed");
            JobsText = ErrorText.Describe(ex, _localizer);
        }

        try
        {
            var blobs = await _integrity.GetBlobCountsAsync();
            var damaged = blobs.Corrupted + blobs.PathMismatch;
            var problems = blobs.Missing + damaged + blobs.Inaccessible;
            IntegrityText = problems == 0
                ? _localizer.GetString("Dashboard_IntegrityOk")
                : _localizer.Format("Dashboard_IntegrityProblems", blobs.Missing.ToString("N0", culture), damaged.ToString("N0", culture), blobs.Inaccessible.ToString("N0", culture));
            var check = await _health.GetLastReportAsync(ArchiveX.Application.Persistence.DatabaseCheckLevel.Quick);
            DatabaseCheckText = check is null
                ? _localizer.GetString("Dashboard_DatabaseNeverChecked")
                : _localizer.Format("Dashboard_DatabaseChecked", check.CheckedUtc.ToLocalTime().ToString("g", culture), _localizer.GetString("Health_" + check.Status));
            IntegrityStatus = problems > 0 ? HealthStatus.Warning : check?.Status ?? HealthStatus.NotChecked;
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "Dashboard: integrity overview failed");
            IntegrityText = ErrorText.Describe(ex, _localizer);
            IntegrityStatus = HealthStatus.Unknown;
        }

        try
        {
            // The backup folder is read off the UI thread (it may be on a slow or disconnected drive).
            var latest = await Task.Run(() => _health.ListBackups().FirstOrDefault(b => b.IsLatestVerified));
            HasNoBackup = latest is null;
            BackupText = latest is null
                ? _localizer.GetString("Dashboard_BackupNone")
                : _localizer.Format("Dashboard_BackupLatest", latest.CreatedUtc.ToLocalTime().ToString("g", culture));
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "Dashboard: backup overview failed");
            BackupText = ErrorText.Describe(ex, _localizer);
        }
    }

    /// <summary>Completes when the per-folder item counts are shown (they load after the rest of the page).</summary>
    public Task SourceCountsLoaded { get; private set; } = Task.CompletedTask;

    private async Task LoadSourceCountsAsync()
    {
        try
        {
            var culture = CultureInfo.CurrentCulture;
            var summaries = await _sources.ListAsync();
            SourceLines.Clear();
            foreach (var source in summaries)
            {
                SourceLines.Add(new InfoLine(
                    source.Source.DisplayName,
                    $"{_localizer.Format("Sources_ItemCount", source.ItemCount.ToString("N0", culture))} · {Labels.Availability(source.Source.Availability, _localizer)}"));
            }
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "Dashboard: folder counts could not be read");
        }
    }

    /// <summary>"Don't show again" on the Get started card (stored in the settings file).</summary>
    public async Task HideGettingStartedAsync()
    {
        ShowGettingStarted = false;
        try
        {
            await _settings.UpdateAsync(s => s with { ShowGettingStarted = false });
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "The Get started preference could not be saved");
        }
    }
}
