using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Jobs;
using ArchiveX.Preview;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>Diagnostics Center: real facts about this installation, redacted export (never uploaded), cache and health actions.</summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    private readonly DiagnosticsService _diagnostics;
    private readonly IJobScheduler _scheduler;
    private readonly IThumbnailCache _thumbnails;
    private readonly TemporaryCopies _copies;
    private readonly IAppPaths _paths;
    private readonly ILocalizer _l;
    private readonly ILogger<DiagnosticsViewModel> _logger;

    public DiagnosticsViewModel(DiagnosticsService diagnostics, IJobScheduler scheduler, IThumbnailCache thumbnails, TemporaryCopies copies, IAppPaths paths, ILocalizer localizer, ILogger<DiagnosticsViewModel> logger)
    {
        _diagnostics = diagnostics;
        _scheduler = scheduler;
        _thumbnails = thumbnails;
        _copies = copies;
        _paths = paths;
        _l = localizer;
        _logger = logger;
    }

    public ObservableCollection<FactLine> Facts { get; } = [];

    public ObservableCollection<FactLine> Failures { get; } = [];

    [ObservableProperty]
    public partial bool IncludeAbsolutePaths { get; set; }

    [ObservableProperty]
    public partial bool HasFailures { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var s = await _diagnostics.GetSnapshotAsync();
            var culture = CultureInfo.CurrentCulture;
            var jobs = s.Jobs is { } j ? _l.Format("Diagnostics_JobsValue", j.Running, j.Pending, j.Paused, j.Interrupted, j.Failed) : "—";
            var facts = new List<FactLine>
            {
                new(_l.GetString("Diagnostics_Version"), s.AppVersion),
                new(_l.GetString("Diagnostics_Os"), s.OsDescription),
                new(_l.GetString("Diagnostics_Runtime"), s.Runtime),
                new(_l.GetString("Diagnostics_DatabaseState"), _l.GetString("DatabaseState_" + s.DatabaseState) + (s.DatabaseFailure is { } f ? " — " + f : string.Empty)),
                new(_l.GetString("Diagnostics_Schema"), s.SchemaVersion.ToString(culture)),
                new(_l.GetString("Diagnostics_DataDir"), s.DataDirectory),
                new(_l.GetString("Diagnostics_VaultDir"), s.VaultDirectory),
                new(_l.GetString("Diagnostics_VaultFree"), s.VaultFreeBytes is { } free ? ReliabilityText.Bytes(free) : "—"),
                new(_l.GetString("Diagnostics_DatabaseFile"), s.DatabasePath),
                new(_l.GetString("Diagnostics_DatabaseSize"), _l.Format("Diagnostics_DatabaseSizeValue", ReliabilityText.Bytes(s.DatabaseBytes), ReliabilityText.Bytes(s.WalBytes))),
                new(_l.GetString("Diagnostics_CacheSize"), s.ThumbnailCache is { } c
                    ? _l.Format("Diagnostics_CacheValue", ReliabilityText.N(c.EntryCount), ReliabilityText.Bytes(c.TotalBytes), ReliabilityText.Bytes(c.LimitBytes))
                    : "—"),
                new(_l.GetString("Diagnostics_Jobs"), jobs),
                new(_l.GetString("Diagnostics_Sources"), _l.Format("Diagnostics_SourcesValue", s.Sources, s.OfflineSources)),
                new(_l.GetString("Diagnostics_LogDir"), s.LogDirectory),
            };
            Facts.Clear();
            foreach (var fact in facts)
            {
                Facts.Add(fact);
            }

            Failures.Clear();
            foreach (var job in s.RecentFailures)
            {
                Failures.Add(new(ReliabilityText.Title(job, _l) + " · " + ReliabilityText.Time(job.FinishedUtc ?? job.CreatedUtc, culture), job.Error ?? string.Empty));
            }

            HasFailures = Failures.Count > 0;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public static string SuggestedReportName => "archivex-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json";

    public async Task ExportAsync(string path)
    {
        IsBusy = true;
        try
        {
            await _diagnostics.ExportAsync(path, new DiagnosticExportOptions { IncludeAbsolutePaths = IncludeAbsolutePaths });
            Show(NoticeSeverity.Success, _l.Format(IncludeAbsolutePaths ? "Diagnostics_ExportedDetailed" : "Diagnostics_Exported", path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(ex, "Diagnostic export failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task<string> BuildSummaryAsync() => _diagnostics.BuildSummaryAsync();

    public void OpenLogFolder()
    {
        try
        {
            // An application-owned directory, passed as a single argument; nothing is executed.
            using var process = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { _paths.LogsDirectory }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogError(ex, "Opening the log folder failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    /// <summary>Disposable derived data only: thumbnails and "open with" copies older than an hour. Never the vault or user files.</summary>
    public async Task ClearCacheAsync()
    {
        IsBusy = true;
        try
        {
            var thumbnails = await _thumbnails.ClearAsync();
            var copies = _copies.Cleanup(TimeSpan.FromHours(1));
            Show(NoticeSeverity.Success, _l.Format("Diagnostics_CacheCleared", ReliabilityText.N(thumbnails), ReliabilityText.N(copies)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
    }

    public async Task CheckDatabaseAsync()
    {
        try
        {
            var result = await _scheduler.EnqueueAsync(JobRequests.CheckDatabase(JobPriority.User, DatabaseCheckLevel.Quick));
            Show(NoticeSeverity.Informational, _l.Format(result.Created ? "Integrity_Queued" : "Integrity_AlreadyQueued", ReliabilityText.Kind(JobKind.DatabaseCheck, _l)));
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public void ReportError(string message) => Show(NoticeSeverity.Error, message);

    public void ReportCopied() => Show(NoticeSeverity.Success, _l.GetString("Diagnostics_Copied"));

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
