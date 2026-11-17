using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>Integrity Center: persisted check results only. "Not checked" and "unknown" are never shown as healthy.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The event pump is disposed by the page (Detach) when it is navigated away from.")]
public sealed partial class IntegrityViewModel : ObservableObject
{
    private static readonly JobKind[] IntegrityKinds = [JobKind.BlobVerification, JobKind.DatabaseCheck, JobKind.SearchIndexRebuild];

    private readonly IntegrityOverviewService _overview;
    private readonly IIntegrityStore _integrity;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly ILocalizer _l;
    private readonly ILogger<IntegrityViewModel> _logger;
    private readonly JobEventPump _pump;

    public IntegrityViewModel(IntegrityOverviewService overview, IIntegrityStore integrity, IJobScheduler scheduler, IJobStore jobs, IUiDispatcher dispatcher, ILocalizer localizer, ILogger<IntegrityViewModel> logger)
    {
        _overview = overview;
        _integrity = integrity;
        _scheduler = scheduler;
        _jobs = jobs;
        _l = localizer;
        _logger = logger;
        _pump = new JobEventPump(scheduler, dispatcher, OnLive, LoadAsync);
    }

    public ObservableCollection<FactLine> DatabaseFacts { get; } = [];

    public ObservableCollection<FactLine> StorageFacts { get; } = [];

    public ObservableCollection<FactLine> OperationFacts { get; } = [];

    public ObservableCollection<RecommendationRow> Recommendations { get; } = [];

    public ObservableCollection<BlobProblemRow> Problems { get; } = [];

    public ObservableCollection<JobRow> RunningChecks { get; } = [];

    [ObservableProperty]
    public partial HealthStatus DatabaseHealth { get; set; }

    [ObservableProperty]
    public partial string DatabaseHealthText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DatabaseGlyph { get; set; } = string.Empty;

    [ObservableProperty]
    public partial HealthStatus StorageHealth { get; set; }

    [ObservableProperty]
    public partial string StorageHealthText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StorageGlyph { get; set; } = string.Empty;

    [ObservableProperty]
    public partial HealthStatus OperationsHealth { get; set; }

    [ObservableProperty]
    public partial string OperationsHealthText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string OperationsGlyph { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasProblems { get; set; }

    [ObservableProperty]
    public partial bool HasRecommendations { get; set; }

    [ObservableProperty]
    public partial bool HasRunningChecks { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    public void Attach() => _pump.Attach();

    public void Detach() => _pump.Dispose();

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var o = await _overview.GetAsync();
            var culture = CultureInfo.CurrentCulture;
            string When(DateTimeOffset? t) => t is { } v ? ReliabilityText.Time(v, culture) : _l.GetString("Integrity_Never");
            string Check(DatabaseCheckReport? r) => r is null
                ? _l.GetString("Integrity_Never")
                : _l.Format("Integrity_CheckResult", ReliabilityText.Health(r.Status, _l), ReliabilityText.Time(r.CheckedUtc, culture), ReliabilityText.N(r.Findings.Count));

            SetHealth(o.DatabaseHealth, v => DatabaseHealth = v, v => DatabaseHealthText = v, v => DatabaseGlyph = v);
            Replace(DatabaseFacts,
            [
                new(_l.GetString("Integrity_LastQuickCheck"), Check(o.LastQuickCheck)),
                new(_l.GetString("Integrity_LastFullCheck"), Check(o.LastFullCheck)),
                new(_l.GetString("Integrity_SchemaVersion"), o.LastQuickCheck is { } q ? $"{q.SchemaVersion} / {q.SupportedSchemaVersion}" : "—"),
                new(_l.GetString("Integrity_LatestBackup"), o.LatestBackup is { } b ? $"{When(b.LastWriteUtc)} · {ReliabilityText.Bytes(b.SizeBytes)}" : _l.GetString("Integrity_NoBackup")),
            ]);

            SetHealth(o.StorageHealth, v => StorageHealth = v, v => StorageHealthText = v, v => StorageGlyph = v);
            var blobs = o.Blobs;
            Replace(StorageFacts,
            [
                new(_l.GetString("Integrity_BlobsTotal"), $"{ReliabilityText.N(blobs.Total)} · {ReliabilityText.Bytes(blobs.TotalBytes)}"),
                new(_l.GetString("Integrity_BlobsVerified"), ReliabilityText.N(blobs.Verified)),
                new(_l.GetString("Integrity_BlobsNotVerified"), ReliabilityText.N(blobs.NotVerified)),
                new(_l.GetString("Integrity_BlobsMissing"), ReliabilityText.N(blobs.Missing)),
                new(_l.GetString("Integrity_BlobsCorrupted"), ReliabilityText.N(blobs.Corrupted + blobs.PathMismatch)),
                new(_l.GetString("Integrity_BlobsInaccessible"), ReliabilityText.N(blobs.Inaccessible)),
                new(_l.GetString("Integrity_LastCompletedScan"), When(o.LastCompletedVaultScanUtc)),
                new(_l.GetString("Integrity_Unregistered"), o.LastVaultDetails is { } d ? ReliabilityText.N(d.UnregisteredFiles) : "—"),
            ]);

            var operations = o.InterruptedJobs + o.InterruptedImports + o.FailedJobs + o.OfflineSources > 0 ? HealthStatus.Warning : HealthStatus.Healthy;
            SetHealth(operations, v => OperationsHealth = v, v => OperationsHealthText = v, v => OperationsGlyph = v);
            Replace(OperationFacts,
            [
                new(_l.GetString("Integrity_InterruptedJobs"), ReliabilityText.N(o.InterruptedJobs)),
                new(_l.GetString("Integrity_InterruptedImports"), ReliabilityText.N(o.InterruptedImports)),
                new(_l.GetString("Integrity_FailedJobs"), ReliabilityText.N(o.FailedJobs)),
                new(_l.GetString("Integrity_OfflineSources"), ReliabilityText.N(o.OfflineSources)),
            ]);

            Replace(Recommendations, o.Recommendations.Select(r => new RecommendationRow(ReliabilityText.Glyph(r.Severity), Recommend(r))).ToArray());
            HasRecommendations = Recommendations.Count > 0;

            var problems = await _integrity.GetBlobProblemsAsync(50);
            Replace(Problems, problems.Select(p => new BlobProblemRow(
                _l.GetString("BlobStatus_" + p.Blob.Status),
                string.Join(", ", p.Items.Select(i => i.DisplayName)),
                p.Items.SelectMany(i => i.ReferencedCopies).FirstOrDefault() is { } copy ? _l.Format("Integrity_OtherCopy", copy) : _l.GetString("Integrity_NoOtherCopy"),
                p.Blob.LastCheckedUtc is { } t ? ReliabilityText.Time(t, culture) : string.Empty)).ToArray());
            HasProblems = Problems.Count > 0;

            await LoadRunningAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "Integrity overview failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsLoading = false;
        }
    }

    public Task CheckDatabaseAsync(DatabaseCheckLevel level) => EnqueueAsync(JobRequests.CheckDatabase(JobPriority.User, level));

    public Task VerifyStorageAsync() => EnqueueAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));

    public Task RebuildIndexAsync() => EnqueueAsync(JobRequests.RebuildSearchIndex());

    private async Task EnqueueAsync(JobRequest request)
    {
        try
        {
            var result = await _scheduler.EnqueueAsync(request);
            Show(NoticeSeverity.Informational, _l.Format(result.Created ? "Integrity_Queued" : "Integrity_AlreadyQueued", ReliabilityText.Kind(request.Kind, _l)));
            await LoadRunningAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private async Task LoadRunningAsync()
    {
        var active = await _jobs.ListAsync(new JobListQuery { States = [JobState.Running, JobState.Pending, JobState.Paused], Limit = 50 });
        Replace(RunningChecks, active.Where(j => IntegrityKinds.Contains(j.Kind))
            .Select(j => new JobRow(j, _scheduler.GetTraits(j.Kind), _scheduler.GetLiveProgress(j.Id), _l)).ToArray());
        HasRunningChecks = RunningChecks.Count > 0;
    }

    private void OnLive(JobChangedEventArgs e) => RunningChecks.FirstOrDefault(r => r.Id == e.Job.Id)?.UpdateProgress(e.LiveProgress);

    private string Recommend(Recommendation r)
    {
        var key = "Recommend_" + r.Code.Replace('.', '_').Replace('-', '_');
        object Arg(string a) =>
            long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? ReliabilityText.N(n)
            : DateTimeOffset.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? ReliabilityText.Time(t, CultureInfo.CurrentCulture)
            : a;
        return r.Arguments.Count == 0 ? _l.GetString(key) : _l.Format(key, r.Arguments.Select(Arg).ToArray());
    }

    private void SetHealth(HealthStatus status, Action<HealthStatus> value, Action<string> text, Action<string> glyph)
    {
        value(status);
        text(ReliabilityText.Health(status, _l));
        glyph(ReliabilityText.Glyph(status));
    }

    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
