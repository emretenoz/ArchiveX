using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.ViewModels;

/// <summary>Referenced Folders: register folders, rescan (reconcile) and unregister.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The CancellationTokenSource is created and disposed within each operation (finally block). Making transient view models IDisposable would make the DI root container retain them.")]
public sealed partial class SourcesViewModel : ObservableObject
{
    private readonly ISourceService _sources;
    private readonly IFolderScanner _scanner;
    private readonly ILocalizer _l;
    private readonly ILogger<SourcesViewModel> _logger;
    private CancellationTokenSource? _scanCts;

    public SourcesViewModel(ISourceService sources, IFolderScanner scanner, ILocalizer localizer, ILogger<SourcesViewModel> logger)
    {
        _sources = sources;
        _scanner = scanner;
        _l = localizer;
        _logger = logger;
    }

    public ObservableCollection<SourceRow> Sources { get; } = [];

    [ObservableProperty]
    public partial SourceRow? Selected { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial string ScanStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity MessageSeverity { get; set; }

    partial void OnSelectedChanged(SourceRow? value) => HasSelection = value is not null && !IsScanning;

    partial void OnIsScanningChanged(bool value) => HasSelection = Selected is not null && !value;

    public async Task LoadAsync()
    {
        try
        {
            var selectedId = Selected?.Id;
            var list = await _sources.ListAsync();
            Sources.Clear();
            foreach (var summary in list)
            {
                Sources.Add(SourceRow.From(summary, _l));
            }

            IsEmpty = Sources.Count == 0;
            Selected = Sources.FirstOrDefault(s => s.Id == selectedId);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
    }

    public async Task AddFolderAsync(string path)
    {
        try
        {
            var source = await _sources.RegisterAsync(path);
            await LoadAsync();
            Selected = Sources.FirstOrDefault(s => s.Id == source.Id);
            await ScanAsync(source.Id);
        }
        catch (Exception ex) when (ex is ArgumentException or CatalogException or IOException)
        {
            Show(InfoBarSeverity.Error, _l.Format("Sources_AddFailed", ex.Message));
        }
    }

    public Task RescanSelectedAsync() => Selected is { } s ? ScanAsync(s.Id) : Task.CompletedTask;

    public void CancelScan() => _scanCts?.Cancel();

    public void ReportError(string message) => Show(InfoBarSeverity.Error, message);

    public async Task RemoveSelectedAsync()
    {
        if (Selected is not { } s)
        {
            return;
        }

        try
        {
            await _sources.RemoveAsync(s.Id);
            Show(InfoBarSeverity.Success, _l.Format("Sources_Removed", s.Name));
            Selected = null;
            await LoadAsync();
        }
        catch (CatalogException ex)
        {
            Show(InfoBarSeverity.Warning, ex.Message);
        }
    }

    private async Task ScanAsync(Guid sourceId)
    {
        if (IsScanning)
        {
            return;
        }

        _scanCts = new CancellationTokenSource();
        IsScanning = true;
        HasMessage = false;
        ScanStatus = _l.GetString("Sources_ScanStarting");
        try
        {
            var culture = CultureInfo.CurrentCulture;
            var progress = new Progress<ScanProgress>(p => ScanStatus = _l.Format("Sources_ScanProgress",
                p.FilesSeen.ToString("N0", culture), p.Added.ToString("N0", culture), p.CurrentDirectory ?? string.Empty));
            var result = await _scanner.ScanAsync(sourceId, progress, _scanCts.Token);
            ShowResult(result);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or CatalogException or IOException)
        {
            _logger.LogError(ex, "Scan failed");
            Show(InfoBarSeverity.Error, _l.Format("Sources_ScanFailed", ex.Message));
        }
        finally
        {
            IsScanning = false;
            _scanCts.Dispose();
            _scanCts = null;
        }

        await LoadAsync();
    }

    private void ShowResult(ScanResult r)
    {
        var culture = CultureInfo.CurrentCulture;
        string N(long v) => v.ToString("N0", culture);
        var (severity, key) = r.Outcome switch
        {
            ScanOutcome.Completed => (InfoBarSeverity.Success, "Sources_ScanCompleted"),
            ScanOutcome.CompletedWithErrors => (InfoBarSeverity.Warning, "Sources_ScanCompletedWithErrors"),
            ScanOutcome.SourceOffline => (InfoBarSeverity.Warning, "Sources_ScanOffline"),
            ScanOutcome.SourceMissing => (InfoBarSeverity.Warning, "Sources_ScanMissing"),
            _ => (InfoBarSeverity.Informational, "Sources_ScanCancelled"),
        };
        var text = _l.Format(key, N(r.FilesSeen), N(r.Added), N(r.Updated), N(r.Moved), N(r.MarkedMissing), N(r.ErrorCount),
            r.Duration.TotalSeconds.ToString("N1", culture));
        if (r.Errors.Count > 0)
        {
            text += Environment.NewLine + string.Join(Environment.NewLine, r.Errors.Take(3).Select(e => $"{e.Path}: {e.Message}"));
        }

        Show(severity, text);
    }

    private void Show(InfoBarSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
