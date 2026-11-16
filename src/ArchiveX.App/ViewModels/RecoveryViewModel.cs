using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Recovery;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Recovery: interrupted and failed operations, safe retries, cleanup of abandoned temporary data and verified database
/// backups with a staged restore. Every destructive step is listed first and needs an explicit confirmation in the page.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The event pump is disposed by the page (Detach) when it is navigated away from.")]
public sealed partial class RecoveryViewModel : ObservableObject
{
    private static readonly TimeSpan ImportWindow = TimeSpan.FromDays(30);

    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly IImportJournal _imports;
    private readonly IIntegrityStore _integrity;
    private readonly IDatabaseHealth _health;
    private readonly TemporaryArtifactService _artifacts;
    private readonly IClock _clock;
    private readonly StartupState _startup;
    private readonly ILocalizer _l;
    private readonly ILogger<RecoveryViewModel> _logger;
    private readonly JobEventPump _pump;

    public RecoveryViewModel(IJobScheduler scheduler, IJobStore jobs, IImportJournal imports, IIntegrityStore integrity, IDatabaseHealth health,
        TemporaryArtifactService artifacts, IClock clock, StartupState startup, ILocalizer localizer, ILogger<RecoveryViewModel> logger)
    {
        _scheduler = scheduler;
        _jobs = jobs;
        _imports = imports;
        _integrity = integrity;
        _health = health;
        _artifacts = artifacts;
        _clock = clock;
        _startup = startup;
        _l = localizer;
        _logger = logger;
        _pump = new JobEventPump(scheduler, _ => { }, LoadAsync);
    }

    public ObservableCollection<JobRow> Operations { get; } = [];

    public ObservableCollection<ImportRecoveryRow> FileImports { get; } = [];

    public ObservableCollection<ArtifactRow> Artifacts { get; } = [];

    public ObservableCollection<BackupRow> Backups { get; } = [];

    [ObservableProperty]
    public partial bool HasOperations { get; set; }

    [ObservableProperty]
    public partial bool HasFileImports { get; set; }

    [ObservableProperty]
    public partial bool HasArtifacts { get; set; }

    [ObservableProperty]
    public partial bool ArtifactsScanned { get; set; }

    [ObservableProperty]
    public partial string ArtifactsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StorageProblemsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasStorageProblems { get; set; }

    [ObservableProperty]
    public partial bool HasScheduledRestore { get; set; }

    [ObservableProperty]
    public partial string ScheduledRestoreText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasRestoreOutcome { get; set; }

    [ObservableProperty]
    public partial string RestoreOutcomeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity RestoreOutcomeSeverity { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity MessageSeverity { get; set; }

    public void Attach() => _pump.Attach();

    public void Detach() => _pump.Dispose();

    public async Task LoadAsync()
    {
        try
        {
            var culture = CultureInfo.CurrentCulture;
            var jobs = await _jobs.ListAsync(new JobListQuery { States = [JobState.Interrupted, JobState.Failed, JobState.Paused], ExcludeAcknowledged = true, Limit = 200 });
            Replace(Operations, jobs.Select(j => new JobRow(j, _scheduler.GetTraits(j.Kind), null, _l)).ToArray());
            HasOperations = Operations.Count > 0;

            // File imports that did not finish on their own (crash, cancel, failure) and whose batch is not active any more.
            var activeBatches = (await _jobs.ListAsync(new JobListQuery { States = [JobState.Pending, JobState.Running, JobState.Paused, JobState.Interrupted], Kind = JobKind.ManagedImport })).Select(j => j.Id).ToHashSet();
            var now = _clock.UtcNow;
            var recent = await _imports.GetRecentAsync(200);
            var importedSources = recent.Where(r => r.State == JobState.Completed).Select(r => r.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Replace(FileImports, recent
                .Where(r => r.State is JobState.Interrupted or JobState.Failed && now - r.UpdatedUtc < ImportWindow
                    && (r.BackgroundJobId is not { } bg || !activeBatches.Contains(bg)) && !importedSources.Contains(r.SourcePath))
                .GroupBy(r => r.SourcePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Select(r => new ImportRecoveryRow(r.Id, Path.GetFileName(r.SourcePath), r.SourcePath, ReliabilityText.Time(r.UpdatedUtc, culture), File.Exists(r.SourcePath),
                    _l.GetString(r.State == JobState.Interrupted ? "Recovery_ImportInterrupted" : "Recovery_ImportFailed") + (r.Error is { } e ? " " + e : string.Empty)))
                .ToArray());
            HasFileImports = FileImports.Count > 0;

            var blobs = await _integrity.GetBlobCountsAsync();
            HasStorageProblems = blobs.Problems > 0;
            StorageProblemsText = _l.Format("Recovery_StorageProblems", ReliabilityText.N(blobs.Missing), ReliabilityText.N(blobs.Corrupted + blobs.PathMismatch), ReliabilityText.N(blobs.Inaccessible));

            LoadBackups();
            var scheduled = _health.GetScheduledRestore();
            HasScheduledRestore = scheduled is not null;
            ScheduledRestoreText = scheduled is null ? string.Empty : _l.Format("Recovery_RestoreScheduled", Path.GetFileName(scheduled.BackupPath));
            if (_startup.Restore is { } outcome)
            {
                HasRestoreOutcome = true;
                RestoreOutcomeSeverity = outcome.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Error;
                RestoreOutcomeText = outcome.Succeeded
                    ? _l.Format("Recovery_RestoreApplied", outcome.BackupFileName, outcome.PreservedDirectory ?? string.Empty)
                    : _l.Format("Recovery_RestoreNotApplied", outcome.BackupFileName, outcome.Message);
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "Recovery overview failed");
            Show(InfoBarSeverity.Error, ex.Message);
        }
    }

    public Task ResumeAsync(JobRow row) => ActAsync(() => _scheduler.ResumeAsync(row.Id));

    public Task RetryAsync(JobRow row) => ActAsync(() => _scheduler.RetryAsync(row.Id));

    public Task CancelAsync(JobRow row) => ActAsync(() => _scheduler.CancelAsync(row.Id));

    public Task DismissAsync(JobRow row) => ActAsync(() => _scheduler.AcknowledgeAsync(row.Id));

    /// <summary>Safe retry: the original is only ever read; importing it again creates a fresh, verified copy.</summary>
    public async Task ReimportAsync(ImportRecoveryRow row)
    {
        if (!File.Exists(row.SourcePath))
        {
            Show(InfoBarSeverity.Warning, _l.Format("Recovery_SourceGone", row.SourcePath));
            return;
        }

        await ActAsync(async () =>
        {
            await _scheduler.EnqueueAsync(JobRequests.Import([new ImportBatchFile(row.SourcePath)], row.Name));
            Show(InfoBarSeverity.Informational, _l.Format("Recovery_ReimportQueued", row.Name));
            return true;
        });
    }

    public async Task FindArtifactsAsync()
    {
        IsBusy = true;
        try
        {
            var found = await _artifacts.FindAsync();
            Replace(Artifacts, found.Select(a => new ArtifactRow(a, _l.GetString("Recovery_ArtifactKind_" + a.Source.Replace('-', '_')))).ToArray());
            HasArtifacts = Artifacts.Count > 0;
            ArtifactsScanned = true;
            ArtifactsText = HasArtifacts
                ? _l.Format("Recovery_ArtifactsFound", ReliabilityText.N(Artifacts.Count), ReliabilityText.Bytes(found.Sum(a => a.SizeBytes)))
                : _l.GetString("Recovery_ArtifactsNone");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public IReadOnlyList<ArtifactRow> SelectedArtifacts => Artifacts.Where(a => a.IsSelected).ToArray();

    /// <summary>Deletes exactly the confirmed artifacts (each re-validated by its source), then verifies and reports.</summary>
    public async Task DeleteArtifactsAsync(IReadOnlyList<ArtifactRow> confirmed)
    {
        IsBusy = true;
        try
        {
            var report = await _artifacts.DeleteAsync(confirmed.Select(a => a.Artifact).ToArray());
            Show(report.Failed.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                _l.Format("Recovery_CleanupDone", ReliabilityText.N(report.Deleted), ReliabilityText.Bytes(report.BytesFreed), ReliabilityText.N(report.Failed.Count)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        await FindArtifactsAsync();
    }

    public async Task CreateBackupAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _health.CreateVerifiedBackupAsync("manual");
            Show(result.IsRestorable ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                result.IsRestorable ? _l.Format("Recovery_BackupCreated", Path.GetFileName(result.Path)) : _l.Format("Recovery_BackupInvalid", string.Join("; ", result.Problems)));
            LoadBackups();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<BackupValidation?> ValidateAsync(BackupRow row)
    {
        IsBusy = true;
        try
        {
            var v = await _health.ValidateBackupAsync(row.Info.Path);
            Show(v.IsRestorable ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                v.IsRestorable
                    ? _l.Format("Recovery_BackupValid", row.Name, v.SchemaVersion, ReliabilityText.N(v.Items), ReliabilityText.N(v.Blobs), ReliabilityText.N(v.Collections), ReliabilityText.N(v.Tags))
                    : _l.Format("Recovery_BackupInvalid", string.Join("; ", v.Problems)));
            return v;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ScheduleRestoreAsync(BackupValidation validation)
    {
        try
        {
            await _health.ScheduleRestoreAsync(validation);
            Show(InfoBarSeverity.Warning, _l.GetString("Recovery_RestoreScheduledRestart"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }

        await LoadAsync();
    }

    public async Task CancelScheduledRestoreAsync()
    {
        _health.CancelScheduledRestore();
        Show(InfoBarSeverity.Informational, _l.GetString("Recovery_RestoreCancelled"));
        await LoadAsync();
    }

    private void LoadBackups()
    {
        var culture = CultureInfo.CurrentCulture;
        Replace(Backups, _health.ListBackups().Take(30)
            .Select(b => new BackupRow(b, b.FileName, ReliabilityText.Bytes(b.SizeBytes), ReliabilityText.Time(b.LastWriteUtc, culture))).ToArray());
    }

    private async Task ActAsync(Func<Task<bool>> action)
    {
        try
        {
            if (!await action())
            {
                Show(InfoBarSeverity.Informational, _l.GetString("Tasks_ActionNotApplicable"));
            }

            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private void Show(InfoBarSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
