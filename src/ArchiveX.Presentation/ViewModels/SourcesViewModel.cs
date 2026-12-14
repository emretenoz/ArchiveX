using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Referenced Folders: register folders, rescan (reconcile) and unregister. Scans run as durable background jobs, so a scan
/// keeps going when the page is left and is resumed after a restart; this page only observes it.
/// Phase 15: storage type, state, capacity and attention per folder; "Check now"; relocating a folder whose drive got another
/// letter or moved (verified automatically, otherwise only after the user confirms); adopting the storage that now answers at
/// the registered path; removing a folder that still has items (they go to Trash, files untouched). Every storage call runs off
/// the UI thread and is bounded by its storage-class timeout.
/// </summary>
public sealed partial class SourcesViewModel : ObservableObject
{
    private readonly ISourceService _sources;
    private readonly SourceStorageService _storage;
    private readonly IJobScheduler _scheduler;
    private readonly ILocalizer _l;
    private readonly ILogger<SourcesViewModel> _logger;
    private readonly IUiDispatcher _dispatcher;
    private readonly PathProtection _protection;
    private Guid? _scanJobId;
    private IUiTimer? _reload;
    private bool _attached;

    public SourcesViewModel(ISourceService sources, SourceStorageService storage, IJobScheduler scheduler, IUiDispatcher dispatcher, ILocalizer localizer,
        ILogger<SourcesViewModel> logger, PathProtection protection)
    {
        _sources = sources;
        _storage = storage;
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _l = localizer;
        _logger = logger;
        _protection = protection;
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
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string ScanStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    /// <summary>The selected folder needs attention (offline, unverified storage, denied access...).</summary>
    [ObservableProperty]
    public partial bool SelectedNeedsAttention { get; set; }

    [ObservableProperty]
    public partial string SelectedAttention { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanConfirmIdentity { get; set; }

    [ObservableProperty]
    public partial bool CanUseCandidate { get; set; }

    partial void OnSelectedChanged(SourceRow? value)
    {
        HasSelection = value is not null && !IsScanning;
        SelectedNeedsAttention = value?.NeedsAttention == true;
        SelectedAttention = value?.AttentionText ?? string.Empty;
        CanConfirmIdentity = value?.CanConfirmIdentity == true && !IsScanning;
        CanUseCandidate = value?.HasCandidate == true && !IsScanning;
    }

    partial void OnIsScanningChanged(bool value) => OnSelectedChanged(Selected);

    /// <summary>Follows storage state changes while the page is shown (coalesced into one reload).</summary>
    public void Attach()
    {
        if (!_attached)
        {
            _attached = true;
            if (_reload is null)
            {
                _reload = _dispatcher.CreateTimer(TimeSpan.FromMilliseconds(400));
                _reload.Tick += OnReloadTick;
            }

            _storage.StateChanged += OnStateChanged;
        }
    }

    public void Detach()
    {
        if (_attached)
        {
            _attached = false;
            _storage.StateChanged -= OnStateChanged;
            _reload?.Cancel();
        }
    }

    private async void OnReloadTick(object? sender, EventArgs e)
    {
        try
        {
            await LoadAsync();
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            // A refresh triggered by a storage event must never end the process (AUD-006); LoadAsync reports its own errors.
            _logger.LogWarning(ex, "Referenced folder refresh failed");
        }
    }

    private void OnStateChanged(object? sender, SourceStateChangedEventArgs e) => _dispatcher.TryEnqueue(() => _reload?.Restart());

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

    /// <param name="path">The folder to register.</param>
    /// <param name="exclusions">What the user chose to leave out before adding (null when there was nothing to ask about).</param>
    public async Task AddFolderAsync(string path, ExclusionSettings? exclusions = null)
    {
        try
        {
            IsBusy = true;
            var source = await _sources.RegisterAsync(path);
            if (exclusions is not null)
            {
                // A removed folder that is added again keeps the folders it already left out.
                var stored = await _sources.GetExclusionSettingsAsync(source.Id);
                var folders = stored.Folders.Concat(exclusions.Folders.Where(f => !stored.Folders.Any(s => string.Equals(s.RelativePath, f.RelativePath, StringComparison.OrdinalIgnoreCase))));
                await _sources.SetExclusionSettingsAsync(source.Id, exclusions with { Folders = [.. folders] });
            }

            await LoadAsync();
            Selected = Sources.FirstOrDefault(s => s.Id == source.Id);
            IsBusy = false;
            await ScanAsync(source.Id);
        }
        catch (Exception ex) when (ex is ArgumentException or CatalogException or IOException or UnauthorizedAccessException)
        {
            Show(NoticeSeverity.Error, _l.Format("Sources_AddFailed", ErrorText.Describe(ex, _l)));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task RescanSelectedAsync() => Selected is { } s ? ScanAsync(s.Id) : Task.CompletedTask;

    /// <summary>Checks the selected folder's storage now (bounded by its timeout) and shows what was found.</summary>
    public async Task CheckSelectedAsync()
    {
        if (Selected is not { } s)
        {
            return;
        }

        try
        {
            IsBusy = true;
            var outcome = await _storage.CheckAsync(s.Id);
            await LoadAsync();
            if (outcome is null)
            {
                return;
            }

            var text = outcome.RelocatedTo is { } moved
                ? _l.Format("Sources_Relocated", s.Name, moved)
                : _l.Format("Sources_CheckResult", s.Name, Labels.SourceState(outcome.Check.State, _l));
            Show(outcome.Check.State == SourceState.Available ? NoticeSeverity.Success : NoticeSeverity.Warning,
                outcome.ScanQueued ? text + " " + _l.GetString("Sources_ScanQueued") : text);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>What relocating the selected folder to <paramref name="newRoot"/> means (nothing changes yet).</summary>
    public async Task<RelocationCheck?> PrepareRelocationAsync(string newRoot)
    {
        if (Selected is not { } s)
        {
            return null;
        }

        try
        {
            IsBusy = true;
            var check = await _storage.CheckRelocationAsync(s.Id, newRoot);
            if (!check.Probe.IsReachable)
            {
                Show(NoticeSeverity.Error, _l.Format("Sources_RelocateUnreachable", newRoot));
                return null;
            }

            return check;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException or ArgumentException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Text explaining why a folder could not be verified (for the confirmation dialog).</summary>
    public string MatchReason(IdentityMatch match) => _l.GetString("Sources_Match_" + match);

    /// <summary>Safety re-audit SR-01: names a missing folder id, which <see cref="IdentityMatch"/> alone reports as verified.</summary>
    public string MatchReason(RelocationCheck check) =>
        check.FolderIdMissing ? _l.GetString("Sources_Match_NoFolderId") : MatchReason(check.Match);

    public async Task RelocateSelectedAsync(string newRoot, bool confirmed)
    {
        if (Selected is not { } s)
        {
            return;
        }

        try
        {
            IsBusy = true;
            await _storage.RelocateAsync(s.Id, newRoot, confirmed);
            var samePath = string.Equals(PathKey.From(newRoot), PathKey.From(s.RawRoot), StringComparison.Ordinal);
            Show(NoticeSeverity.Success, samePath ? _l.Format("Sources_StorageAccepted", s.Name) : _l.Format("Sources_Relocated", s.Name, newRoot));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException or ArgumentException)
        {
            Show(NoticeSeverity.Error, _l.Format("Sources_RelocateFailed", ErrorText.Describe(ex, _l)));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task<SourceRemovalPreview> PreviewRemovalAsync(Guid sourceId) => _storage.PreviewRemovalAsync(sourceId);

    public async Task RemoveSelectedWithItemsAsync()
    {
        if (Selected is not { } s)
        {
            return;
        }

        try
        {
            await _storage.RemoveWithItemsAsync(s.Id);
            Show(NoticeSeverity.Success, _l.Format("Sources_RemovingWithItems", s.Name));
            Selected = null;
            await LoadAsync();
        }
        catch (Exception ex) when (ex is CatalogException or DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Warning, ErrorText.Describe(ex, _l));
        }
    }

    public void CancelScan()
    {
        if (_scanJobId is { } id)
        {
            _ = _scheduler.CancelAsync(id);
        }
    }

    /// <summary>Phase 15: scans are pausable; a paused scan continues from its checkpoint (Background Tasks → Resume).</summary>
    public void PauseScan()
    {
        if (_scanJobId is { } id)
        {
            _ = _scheduler.PauseAsync(id);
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
                        s.MarkedMissing, s.MarkedInaccessible, 0, 0, [], s.Errors, TimeSpan.FromMilliseconds(s.DurationMs))
                    {
                        DisconnectedDuringScan = s.Disconnected,
                        Relocated = s.Relocated,
                    });
                    break;
                case JobState.Cancelled:
                    Show(NoticeSeverity.Informational, _l.GetString("Sources_ScanCancelledJob"));
                    break;
                case JobState.Paused:
                    Show(NoticeSeverity.Informational, _l.GetString("Sources_ScanPaused"));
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
            ScanOutcome.SourceOffline when r.DisconnectedDuringScan => (NoticeSeverity.Warning, "Sources_ScanDisconnected"),
            ScanOutcome.SourceOffline => (NoticeSeverity.Warning, "Sources_ScanOffline"),
            ScanOutcome.SourceMissing => (NoticeSeverity.Warning, "Sources_ScanMissing"),
            ScanOutcome.IdentityMismatch => (NoticeSeverity.Warning, "Sources_ScanIdentityMismatch"),
            ScanOutcome.SourceInaccessible => (NoticeSeverity.Warning, "Sources_ScanInaccessible"),
            _ => (NoticeSeverity.Informational, "Sources_ScanCancelled"),
        };
        var text = _l.Format(key, N(r.FilesSeen), N(r.Added), N(r.Updated), N(r.Moved), N(r.MarkedMissing), N(r.ErrorCount),
            r.Duration.TotalSeconds.ToString("N1", culture));
        if (r.Relocated > 0)
        {
            text += " " + _l.Format("Sources_ScanRelocated", N(r.Relocated));
        }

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
