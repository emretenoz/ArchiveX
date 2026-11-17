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
/// Recovery: interrupted and failed operations, safe retries, cleanup of abandoned temporary data, verified database backups
/// with a staged restore, retention, damaged-database handling and restoring vault files from a user copy. Every destructive
/// step is listed first and needs an explicit confirmation in the page. Phase 10: the backup and damage sections work while the
/// library database is closed (that is when they matter most).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The event pump and the backup cancellation are disposed by the page (Detach) when it is navigated away from.")]
public sealed partial class RecoveryViewModel : ObservableObject
{
    private static readonly TimeSpan ImportWindow = TimeSpan.FromDays(30);

    /// <summary>Retention choices offered in the page (0 = keep every backup, the default).</summary>
    public static readonly int[] RetentionChoices = [0, 3, 5, 10, 20];

    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly IImportJournal _imports;
    private readonly IIntegrityStore _integrity;
    private readonly IDatabaseHealth _health;
    private readonly ILibraryDatabase _database;
    private readonly TemporaryArtifactService _artifacts;
    private readonly IClock _clock;
    private readonly StartupState _startup;
    private readonly ILocalizer _l;
    private readonly ILogger<RecoveryViewModel> _logger;
    private readonly JobEventPump _pump;
    private CancellationTokenSource? _backupCts;
    private bool _loadingRetention;

    public RecoveryViewModel(IJobScheduler scheduler, IJobStore jobs, IImportJournal imports, IIntegrityStore integrity, IDatabaseHealth health,
        ILibraryDatabase database, TemporaryArtifactService artifacts, IClock clock, StartupState startup, ILocalizer localizer, ILogger<RecoveryViewModel> logger)
    {
        _scheduler = scheduler;
        _jobs = jobs;
        _imports = imports;
        _integrity = integrity;
        _health = health;
        _database = database;
        _artifacts = artifacts;
        _clock = clock;
        _startup = startup;
        _l = localizer;
        _logger = logger;
        _pump = new JobEventPump(scheduler, _ => { }, LoadAsync);
        RetentionOptions = RetentionChoices.Select(n => n == 0 ? _l.GetString("Recovery_RetentionKeepAll") : _l.Format("Recovery_RetentionKeepN", n)).ToArray();
    }

    public ObservableCollection<JobRow> Operations { get; } = [];

    public ObservableCollection<ImportRecoveryRow> FileImports { get; } = [];

    public ObservableCollection<ArtifactRow> Artifacts { get; } = [];

    public ObservableCollection<BackupRow> Backups { get; } = [];

    public IReadOnlyList<string> RetentionOptions { get; }

    public bool IsLibraryOpen => _database.State == DatabaseState.Ready;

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

    /// <summary>Phase 10: the library database is closed (damaged, newer, unreadable).</summary>
    [ObservableProperty]
    public partial bool IsDatabaseUnavailable { get; set; }

    [ObservableProperty]
    public partial string DatabaseUnavailableText { get; set; } = string.Empty;

    /// <summary>Phase 10: closed because it is damaged: offer restore, or keep using it after a preserved copy.</summary>
    [ObservableProperty]
    public partial bool IsDatabaseDamaged { get; set; }

    /// <summary>Phase 10: what happened at this start (unexpected end, recovered imports, restore) — recovered vs. not.</summary>
    [ObservableProperty]
    public partial bool HasStartupReport { get; set; }

    [ObservableProperty]
    public partial string StartupReportText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity StartupReportSeverity { get; set; }

    [ObservableProperty]
    public partial bool IsBackingUp { get; set; }

    [ObservableProperty]
    public partial double BackupProgress { get; set; }

    [ObservableProperty]
    public partial string BackupProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BackupsSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int RetentionIndex { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity MessageSeverity { get; set; }

    public void Attach()
    {
        if (IsLibraryOpen)
        {
            _pump.Attach();
        }
    }

    public void Detach()
    {
        _pump.Dispose();
        _backupCts?.Cancel();
    }

    public async Task LoadAsync()
    {
        LoadDatabaseState();
        LoadBackups();
        LoadRestoreState();
        if (!IsLibraryOpen)
        {
            return;
        }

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

            _loadingRetention = true;
            RetentionIndex = Math.Max(0, Array.IndexOf(RetentionChoices, _health.GetRetentionPolicy().KeepNewest));
            _loadingRetention = false;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "Recovery overview failed");
            Show(InfoBarSeverity.Error, ex.Message);
        }
    }

    private void LoadDatabaseState()
    {
        IsDatabaseUnavailable = !IsLibraryOpen;
        IsDatabaseDamaged = _database.FailureKind == DatabaseFailureKind.Damaged;
        var latest = _health.ListBackups().FirstOrDefault(b => b.IsLatestVerified);
        DatabaseUnavailableText = !IsDatabaseUnavailable ? string.Empty
            : IsDatabaseDamaged
                ? _l.Format("Recovery_DatabaseDamaged", latest is null ? _l.GetString("Recovery_NoVerifiedBackup") : _l.Format("Recovery_LatestVerified", latest.FileName, ReliabilityText.Time(latest.CreatedUtc, CultureInfo.CurrentCulture)))
                : _l.Format("Recovery_DatabaseClosed", _database.FailureReason ?? string.Empty);

        // What this start did, in terms of recovered / not recovered.
        var lines = new List<string>();
        var severity = InfoBarSeverity.Informational;
        if (_database.PreviousSessionEndedUnexpectedly)
        {
            lines.Add(_l.GetString("Recovery_ReportUnclean"));
        }

        if (_startup.Recovery is { InterruptedJobs: > 0 } imports)
        {
            lines.Add(_l.Format("Recovery_ReportImports", ReliabilityText.N(imports.InterruptedJobs), ReliabilityText.N(imports.StagingFilesRemoved), ReliabilityText.N(imports.OrphanBlobsKept)));
        }

        if (_health.GetLastRestoreOutcome() is { } restore && _startup.Restore is not null)
        {
            if (restore.ResumedAfterInterruption)
            {
                lines.Add(_l.GetString(restore.Succeeded ? "Recovery_ReportRestoreResumed" : "Recovery_ReportRestoreRolledBack"));
            }

            if (restore.Verification is { } v)
            {
                lines.Add(v.HasUnrecoverableLoss
                    ? _l.Format("Recovery_ReportVerificationLoss", ReliabilityText.N(v.BlobsMissing), ReliabilityText.N(v.Blobs))
                    : _l.Format("Recovery_ReportVerificationOk", ReliabilityText.N(v.Items), ReliabilityText.N(v.Blobs)));
                if (v.SourcesUnreachable > 0)
                {
                    lines.Add(_l.Format("Recovery_ReportUnreachable", ReliabilityText.N(v.ReferencedInUnreachableSources), ReliabilityText.N(v.SourcesUnreachable)));
                }

                severity = v.HasUnrecoverableLoss || !v.DatabaseHealthy ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            }
            else if (restore.Succeeded)
            {
                lines.Add(_l.GetString("Recovery_ReportVerificationPending"));
            }

            if (restore.KeepDatabaseClosed)
            {
                severity = InfoBarSeverity.Error;
            }
        }

        HasStartupReport = lines.Count > 0;
        StartupReportText = string.Join(Environment.NewLine, lines);
        StartupReportSeverity = severity;
    }

    private void LoadRestoreState()
    {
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

    /// <summary>Phase 10: progress and cancellation; a cancelled or failed backup leaves no backup behind.</summary>
    public async Task CreateBackupAsync()
    {
        if (IsBackingUp)
        {
            return;
        }

        IsBackingUp = true;
        BackupProgress = 0;
        BackupProgressText = _l.GetString("Recovery_BackupCopying");
        _backupCts = new CancellationTokenSource();
        var progress = new Progress<BackupProgress>(p =>
        {
            BackupProgress = p.Stage == BackupStage.Validating ? 100 : p.PagesTotal == 0 ? 0 : 100.0 * p.PagesDone / p.PagesTotal;
            BackupProgressText = _l.GetString(p.Stage == BackupStage.Validating ? "Recovery_BackupValidating" : "Recovery_BackupCopying");
        });
        try
        {
            var result = await _health.CreateVerifiedBackupAsync("manual", progress, _backupCts.Token);
            Show(result.IsRestorable ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                result.IsRestorable ? _l.Format("Recovery_BackupCreated", Path.GetFileName(result.Path)) : _l.Format("Recovery_BackupInvalid", string.Join("; ", result.Problems)));
        }
        catch (OperationCanceledException)
        {
            Show(InfoBarSeverity.Informational, _l.GetString("Recovery_BackupCancelled"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, _l.Format("Recovery_BackupFailed", ex.Message));
        }
        finally
        {
            IsBackingUp = false;
            _backupCts.Dispose();
            _backupCts = null;
        }

        LoadBackups();
    }

    public void CancelBackup() => _backupCts?.Cancel();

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
            LoadBackups();
            return v;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Phase 10: validation plus comparison with the current catalog for the confirmation dialog.</summary>
    public async Task<RestorePreview?> PreviewRestoreAsync(BackupRow row)
    {
        IsBusy = true;
        try
        {
            var preview = await _health.PreviewRestoreAsync(row.Info.Path);
            if (!preview.CanRestore)
            {
                Show(InfoBarSeverity.Error, _l.Format("Recovery_BackupInvalid", string.Join("; ", preview.Backup.Problems)));
                LoadBackups();
                return null;
            }

            return preview;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Localized consequences of a restore, from the preview's note codes.</summary>
    public string DescribeRestore(BackupRow row, RestorePreview preview)
    {
        var v = preview.Backup;
        var text = _l.Format("Recovery_RestoreConfirmText", row.Name, row.When,
            ReliabilityText.N(v.Items), ReliabilityText.N(v.Blobs), ReliabilityText.N(v.Collections), ReliabilityText.N(v.Tags));
        if (preview.Current is { } current)
        {
            text += Environment.NewLine + Environment.NewLine + _l.Format("Recovery_RestoreCurrent", ReliabilityText.N(current.Items), ReliabilityText.N(current.Blobs), ReliabilityText.N(current.Collections), ReliabilityText.N(current.Tags));
        }

        foreach (var note in preview.Notes)
        {
            text += Environment.NewLine + "• " + _l.GetString("RecoveryNote_" + note.Replace('.', '_').Replace('-', '_'));
        }

        return text + Environment.NewLine + Environment.NewLine + _l.GetString("Recovery_RestoreScope");
    }

    public async Task ScheduleRestoreAsync(BackupValidation validation)
    {
        IsBusy = true;
        try
        {
            var scheduled = await _health.ScheduleRestoreAsync(validation);
            Show(InfoBarSeverity.Warning, scheduled.SafetyBackupFileName is { } safety
                ? _l.Format("Recovery_RestoreScheduledWithSafety", safety)
                : _l.GetString("Recovery_RestoreScheduledRestart"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or DbException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync();
    }

    public async Task CancelScheduledRestoreAsync()
    {
        // The restore is only cancelled when its marker is really gone; otherwise it would still run at the next start.
        var stillScheduled = !_health.CancelScheduledRestore() && _health.GetScheduledRestore() is not null;
        Show(stillScheduled ? InfoBarSeverity.Error : InfoBarSeverity.Informational,
            _l.GetString(stillScheduled ? "Recovery_RestoreCancelFailed" : "Recovery_RestoreCancelled"));
        await LoadAsync();
    }

    /// <summary>Phase 10: read-only comparison of the catalog with the vault and referenced folders.</summary>
    public async Task CheckStorageAsync()
    {
        IsBusy = true;
        try
        {
            var report = await _health.CheckCatalogAgainstStorageAsync();
            var text = report.HasUnrecoverableLoss
                ? _l.Format("Recovery_StorageCheckLoss", ReliabilityText.N(report.BlobsMissing), ReliabilityText.N(report.Blobs))
                : !report.VaultReachable && report.Blobs > 0
                    ? _l.GetString("Recovery_StorageCheckVaultOffline")
                    : _l.Format("Recovery_StorageCheckOk", ReliabilityText.N(report.Items), ReliabilityText.N(report.Blobs));
            if (report.SourcesUnreachable > 0)
            {
                text += " " + _l.Format("Recovery_ReportUnreachable", ReliabilityText.N(report.ReferencedInUnreachableSources), ReliabilityText.N(report.SourcesUnreachable));
            }

            if (!report.DatabaseHealthy)
            {
                text += " " + _l.GetString("Recovery_StorageCheckDatabase");
            }

            Show(report.HasUnrecoverableLoss || !report.DatabaseHealthy ? InfoBarSeverity.Warning : InfoBarSeverity.Success, text);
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

    /// <summary>Phase 10: restore missing/damaged vault files from the user's own copy (SHA-256 verified, a durable job).</summary>
    public async Task RestoreBlobsAsync(string folder)
    {
        await ActAsync(async () =>
        {
            await _scheduler.EnqueueAsync(JobRequests.RestoreBlobs(folder));
            Show(InfoBarSeverity.Informational, _l.GetString("Recovery_BlobRestoreQueued"));
            return true;
        });
    }

    /// <summary>Phase 10, explicit user decision after a confirmation: keep using a damaged database (a copy is preserved first).</summary>
    public async Task AcceptDamagedAsync()
    {
        IsBusy = true;
        try
        {
            var preserved = await _health.AcceptDamagedDatabaseAsync();
            Show(InfoBarSeverity.Warning, _l.Format("Recovery_DamageAccepted", preserved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnRetentionIndexChanged(int value)
    {
        if (_loadingRetention || !IsLibraryOpen || value < 0 || value >= RetentionChoices.Length)
        {
            return;
        }

        _ = SaveRetentionAsync(RetentionChoices[value]);
    }

    private async Task SaveRetentionAsync(int keep)
    {
        try
        {
            await _health.SetRetentionPolicyAsync(new BackupRetentionPolicy(keep));
            LoadBackups();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
    }

    public Task<RetentionPlan> PlanRetentionAsync() => _health.PlanRetentionAsync();

    public async Task ApplyRetentionAsync(RetentionPlan confirmed)
    {
        IsBusy = true;
        try
        {
            var result = await _health.ApplyRetentionAsync(confirmed);
            Show(result.Failed.Count == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                _l.Format("Recovery_RetentionDone", ReliabilityText.N(result.Deleted), ReliabilityText.Bytes(result.BytesFreed), ReliabilityText.N(result.Failed.Count)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {
            Show(InfoBarSeverity.Error, ex.Message);
        }
        finally
        {
            IsBusy = false;
        }

        LoadBackups();
    }

    private void LoadBackups()
    {
        var culture = CultureInfo.CurrentCulture;
        var all = _health.ListBackups();
        Replace(Backups, all.Take(50).Select(b => new BackupRow(b, b.FileName, ReliabilityText.Bytes(b.SizeBytes), ReliabilityText.Time(b.CreatedUtc, culture),
            string.Join(" · ", new[]
            {
                _l.GetString("BackupOrigin_" + b.Origin),
                _l.GetString("BackupStatus_" + b.Status),
                b.Manifest is { SchemaVersion: > 0 } m ? _l.Format("Recovery_BackupSchema", m.SchemaVersion) : null,
                b.IsLatestVerified ? _l.GetString("Recovery_BackupProtected") : null,
            }.Where(s => !string.IsNullOrEmpty(s))),
            b.IsLatestVerified)).ToArray());
        BackupsSummary = all.Count == 0
            ? _l.GetString("Recovery_BackupsNone")
            : _l.Format("Recovery_BackupsSummary", ReliabilityText.N(all.Count), ReliabilityText.Bytes(all.Sum(b => b.SizeBytes)), ReliabilityText.N(all.Count(b => b.Status == BackupRecordStatus.Verified)));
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
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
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
