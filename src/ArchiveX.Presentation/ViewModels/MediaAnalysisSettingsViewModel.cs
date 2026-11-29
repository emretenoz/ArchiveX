using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Media;
using Microsoft.Extensions.Logging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Settings section for media analysis (Phase 13, ADR-094): on by default, the separate opt-in for storing GPS coordinates, what
/// is stored, and the actions "analyse now", "analyse everything again" and "remove media records". Every catalog call runs off
/// the UI thread through the services; overlapping status loads keep only the newest result.
/// </summary>
public sealed partial class MediaAnalysisSettingsViewModel : ObservableObject
{
    private readonly MediaAnalysisService _service;
    private readonly ILocalizer _l;
    private readonly ILogger<MediaAnalysisSettingsViewModel> _logger;
    private bool _loading;
    private int _generation;

    public MediaAnalysisSettingsViewModel(MediaAnalysisService service, ILocalizer localizer, ILogger<MediaAnalysisSettingsViewModel> logger)
    {
        _service = service;
        _l = localizer;
        _logger = logger;
        Limits = localizer.Format("Media_Limits",
            (MediaLimits.MaxImageFileBytes / (1024 * 1024)).ToString(CultureInfo.CurrentCulture),
            ((int)MediaLimits.FileTimeout.TotalSeconds).ToString(CultureInfo.CurrentCulture));
    }

    public string Limits { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool StoresLocations { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LocationText { get; set; } = string.Empty;

    /// <summary>Analysis is off but records are still stored (and searchable) — said explicitly.</summary>
    [ObservableProperty]
    public partial bool HasLeftover { get; set; }

    [ObservableProperty]
    public partial string LeftoverText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool CanClear { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    private Task _latestLoad = Task.CompletedTask;

    /// <summary>
    /// Reloads the status. A load that a newer one supersedes skips its own update, so the caller waits for the newest load instead
    /// (found in Check #2 final remediation: under load, an awaited reload returned before the reload queued by a setting change and
    /// left the page showing the state from before that change).
    /// </summary>
    public async Task LoadAsync()
    {
        var load = LoadOnceAsync();
        _latestLoad = load;
        await load;
        while (!ReferenceEquals(load, _latestLoad))
        {
            load = _latestLoad;
            await load;
        }
    }

    private async Task LoadOnceAsync()
    {
        var generation = ++_generation;
        try
        {
            var status = await _service.GetStatusAsync();
            if (generation != _generation)
            {
                return;
            }

            _loading = true;
            IsEnabled = status.Enabled;
            StoresLocations = status.StoresLocations;
            _loading = false;
            var c = CultureInfo.CurrentCulture;
            var n = status.Counts;
            StatusText = _l.Format("Media_Status", n.Analyzed.ToString("N0", c), n.Candidates.ToString("N0", c), n.Unsupported.ToString("N0", c),
                    n.Damaged.ToString("N0", c), n.OtherFailures.ToString("N0", c), n.Fingerprinted.ToString("N0", c), n.InVisualGroups.ToString("N0", c),
                    n.InBursts.ToString("N0", c))
                + (status.ActiveJob is { } job ? " " + _l.GetString(MediaAnalysisService.ModeOf(job) == MediaAnalysisMode.Clear ? "Media_Clearing" : "Media_Running") : string.Empty);
            LocationText = _l.Format(status.StoresLocations ? "Media_LocationsStored" : "Media_LocationsWithheld",
                n.WithLocation.ToString("N0", c), n.WithStoredCoordinates.ToString("N0", c));
            HasLeftover = !status.Enabled && n.Recorded > 0;
            LeftoverText = HasLeftover ? _l.Format("Media_Leftover", n.Recorded.ToString("N0", c)) : string.Empty;
            CanClear = n.Recorded > 0;
            // HasError is reset when the next action starts, not here: a reload after a failed action must not hide its error.
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Fail(ex);
        }
        finally
        {
            _loading = false;
        }
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_loading)
        {
            _ = RunAsync(() => _service.SetEnabledAsync(value));
        }
    }

    partial void OnStoresLocationsChanged(bool value)
    {
        if (!_loading)
        {
            _ = RunAsync(() => _service.SetStoresLocationsAsync(value));
        }
    }

    /// <summary>Analyses new and changed files now (<paramref name="everything"/>: every file again).</summary>
    public Task AnalyzeNowAsync(bool everything) => RunAsync(() => _service.AnalyzeNowAsync(everything));

    /// <summary>Removes every media record (after the page confirmed). Turns analysis off; files, descriptions and tags are untouched.</summary>
    public Task ClearAsync() => RunAsync(() => _service.ClearAsync());

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        HasError = false;
        try
        {
            await action();
        }
        catch (Exception ex) when (IsExpected(ex) || ex is OperationCanceledException)
        {
            Fail(ex);
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
    }

    private void Fail(Exception ex)
    {
        _logger.LogWarning(ex, "Media analysis settings operation failed");
        HasError = true;
        ErrorMessage = ErrorText.Describe(ex, _l);
    }

    private static bool IsExpected(Exception ex) => ex is DbException or InvalidOperationException or IOException or FormatException;
}
