using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Referenced Folders: register folders, rescan (reconcile) and unregister. Scans run as durable background jobs, so a scan
/// keeps going when the page is left and is resumed after a restart; this page only observes it.
/// </summary>
public sealed partial class SourcesViewModel : ObservableObject
{
    private readonly ISourceService _sources;
    private readonly IJobScheduler _scheduler;
    private readonly ILocalizer _l;
    private readonly ILogger<SourcesViewModel> _logger;
    private readonly IUiDispatcher _dispatcher;
    private Guid? _scanJobId;

    public SourcesViewModel(ISourceService sources, IJobScheduler scheduler, IUiDispatcher dispatcher, ILocalizer localizer, ILogger<SourcesViewModel> logger)
    {
        _sources = sources;
        _scheduler = scheduler;
        _dispatcher = dispatcher;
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
    public partial NoticeSeverity MessageSeverity { get; set; }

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
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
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
            Show(NoticeSeverity.Error, _l.Format("Sources_AddFailed", ErrorText.Describe(ex, _l)));
        }
    }

    public Task RescanSelectedAsync() => Selected is { } s ? ScanAsync(s.Id) : Task.CompletedTask;

    public void CancelScan()
    {
        if (_scanJobId is { } id)
        {
            _ = _scheduler.CancelAsync(id);
        }
    }

    public void ReportError(string message) => Show(NoticeSeverity.Error, message);

    public async Task RemoveSelectedAsync()
    {
        if (Selected is not { } s)
        {
            return;
        }

        try
        {
            await _sources.RemoveAsync(s.Id);
            Show(NoticeSeverity.Success, _l.Format("Sources_Removed", s.Name));
            Selected = null;
            await LoadAsync();
        }
        catch (Exception ex) when (ex is CatalogException or DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Warning, ErrorText.Describe(ex, _l));
        }
    }

    private async Task ScanAsync(Guid sourceId)
    {
        if (IsScanning)
        {
            return;
        }

        IsScanning = true;
        HasMessage = false;
        ScanStatus = _l.GetString("Sources_ScanStarting");
        var culture = CultureInfo.CurrentCulture;
        void OnChanged(object? sender, JobChangedEventArgs e)
        {
            if (e.Job.Id == _scanJobId && e.LiveProgress is { } p)
            {
                _dispatcher.TryEnqueue(() => ScanStatus = _l.Format("Sources_ScanProgressJob", p.ItemsDone.ToString("N0", culture), p.Detail ?? string.Empty));
            }
        }

        _scheduler.JobChanged += OnChanged;
        try
        {
            var name = Sources.FirstOrDefault(s => s.Id == sourceId)?.Name ?? string.Empty;
            var job = (await _scheduler.EnqueueAsync(JobRequests.Scan(sourceId, name))).Job;
            _scanJobId = job.Id;
            var final = await _scheduler.WaitForSettledAsync(job.Id);
            switch (final.State)
            {
                case JobState.Completed when final.ResultJson is { } json:
                    var s = JobJson.Deserialize<ArchiveX.Indexing.Scanning.FolderScanSummary>(json, "result");
                    ShowResult(new ScanResult(sourceId, Enum.Parse<ScanOutcome>(s.Outcome), s.FilesSeen, s.Added, s.Updated, s.Moved,
                        s.MarkedMissing, s.MarkedInaccessible, 0, 0, [], s.Errors, TimeSpan.FromMilliseconds(s.DurationMs)));
                    break;
                case JobState.Cancelled:
                    Show(NoticeSeverity.Informational, _l.GetString("Sources_ScanCancelledJob"));
                    break;
                case JobState.Failed:
                    Show(NoticeSeverity.Error, _l.Format("Sources_ScanFailed", final.Error ?? string.Empty));
                    break;
                default:
                    Show(NoticeSeverity.Informational, _l.Format("Sources_ScanState", ReliabilityText.State(final.State, _l)));
                    break;
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or CatalogException or IOException or JobFailedException)
        {
            _logger.LogError(ex, "Scan failed");
            Show(NoticeSeverity.Error, _l.Format("Sources_ScanFailed", ErrorText.Describe(ex, _l)));
        }
        finally
        {
            _scheduler.JobChanged -= OnChanged;
            IsScanning = false;
            _scanJobId = null;
        }

        await LoadAsync();
    }

    private void ShowResult(ScanResult r)
    {
        var culture = CultureInfo.CurrentCulture;
        string N(long v) => v.ToString("N0", culture);
        var (severity, key) = r.Outcome switch
        {
            ScanOutcome.Completed => (NoticeSeverity.Success, "Sources_ScanCompleted"),
            ScanOutcome.CompletedWithErrors => (NoticeSeverity.Warning, "Sources_ScanCompletedWithErrors"),
            ScanOutcome.SourceOffline => (NoticeSeverity.Warning, "Sources_ScanOffline"),
            ScanOutcome.SourceMissing => (NoticeSeverity.Warning, "Sources_ScanMissing"),
            _ => (NoticeSeverity.Informational, "Sources_ScanCancelled"),
        };
        var text = _l.Format(key, N(r.FilesSeen), N(r.Added), N(r.Updated), N(r.Moved), N(r.MarkedMissing), N(r.ErrorCount),
            r.Duration.TotalSeconds.ToString("N1", culture));
        if (r.Errors.Count > 0)
        {
            text += Environment.NewLine + string.Join(Environment.NewLine, r.Errors.Take(3).Select(e => $"{e.Path}: {e.Message}"));
        }

        Show(severity, text);
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
