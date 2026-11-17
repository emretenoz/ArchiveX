using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Settings section for content indexing (Phase 12, ADR-088): the user's opt-in, what is stored, and the actions "index now"
/// and "remove extracted text". Every catalog call runs off the UI thread through the services; overlapping status loads keep
/// only the newest result.
/// </summary>
public sealed partial class ContentIndexSettingsViewModel : ObservableObject
{
    private readonly ContentIndexService _service;
    private readonly ILocalizer _l;
    private readonly ILogger<ContentIndexSettingsViewModel> _logger;
    private bool _loading;
    private int _generation;

    public ContentIndexSettingsViewModel(ContentIndexService service, ILocalizer localizer, ILogger<ContentIndexSettingsViewModel> logger)
    {
        _service = service;
        _l = localizer;
        _logger = logger;
        SupportedTypes = string.Join(", ", ContentFormats.Extensions.Select(e => "." + e));
        Limits = localizer.Format("ContentIndex_Limits",
            (ContentLimits.MaxFileBytes / (1024 * 1024)).ToString(CultureInfo.CurrentCulture),
            ContentLimits.MaxCharacters.ToString("N0", CultureInfo.CurrentCulture),
            ((int)ContentLimits.Timeout.TotalSeconds).ToString(CultureInfo.CurrentCulture));
    }

    public string SupportedTypes { get; }

    public string Limits { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>Indexing is off but extracted text is still stored (and searchable) — said explicitly (milestone, privacy).</summary>
    [ObservableProperty]
    public partial bool HasLeftoverText { get; set; }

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

    public async Task LoadAsync()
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
            _loading = false;
            var c = CultureInfo.CurrentCulture;
            var counts = status.Counts;
            StatusText = _l.Format("ContentIndex_Status", counts.WithText.ToString("N0", c), counts.Candidates.ToString("N0", c),
                counts.Skipped.ToString("N0", c), counts.Failed.ToString("N0", c))
                + (status.ActiveJob is { } job ? " " + _l.GetString(ContentIndexService.ModeOf(job) == ContentIndexMode.Clear ? "ContentIndex_Clearing" : "ContentIndex_Running") : string.Empty);
            HasLeftoverText = !status.Enabled && counts.WithText > 0;
            LeftoverText = HasLeftoverText ? _l.Format("ContentIndex_Leftover", counts.WithText.ToString("N0", c)) : string.Empty;
            CanClear = counts.WithText > 0 || counts.Indexed + counts.Skipped + counts.Failed > 0;
            HasError = false;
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
            _ = SetEnabledAsync(value);
        }
    }

    private async Task SetEnabledAsync(bool enabled)
    {
        IsBusy = true;
        try
        {
            await _service.SetEnabledAsync(enabled);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Fail(ex);
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
    }

    /// <summary>Queues an incremental extraction now (only when indexing is on).</summary>
    public async Task IndexNowAsync()
    {
        try
        {
            await _service.QueueIfEnabledAsync();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Fail(ex);
        }

        await LoadAsync();
    }

    /// <summary>Removes all extracted text (after the page confirmed). Turns indexing off; files and records are untouched.</summary>
    public async Task ClearAsync()
    {
        IsBusy = true;
        try
        {
            await _service.ClearAsync();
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
        _logger.LogWarning(ex, "Content indexing settings operation failed");
        HasError = true;
        ErrorMessage = ErrorText.Describe(ex, _l);
    }

    private static bool IsExpected(Exception ex) => ex is DbException or InvalidOperationException or IOException or FormatException;
}
