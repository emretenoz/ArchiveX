using System.Globalization;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Integrity;

/// <summary>A suggested next step. <see cref="Code"/> selects a localized text; <see cref="Arguments"/> fill it.</summary>
public sealed record Recommendation(string Code, HealthStatus Severity, IReadOnlyList<string> Arguments);

/// <summary>Everything the Integrity Center shows, computed only from persisted results (nothing is estimated or invented).</summary>
public sealed record IntegrityOverview(
    HealthStatus DatabaseHealth,
    DatabaseCheckReport? LastQuickCheck,
    DatabaseCheckReport? LastFullCheck,
    BackupInfo? LatestBackup,
    HealthStatus StorageHealth,
    BlobHealthCounts Blobs,
    IntegrityRun? LastVaultRun,
    VaultRunDetails? LastVaultDetails,
    DateTimeOffset? LastCompletedVaultScanUtc,
    int InterruptedJobs,
    int InterruptedImports,
    int FailedJobs,
    int OfflineSources,
    IReadOnlyList<Recommendation> Recommendations);

public sealed class IntegrityOverviewService
{
    private static readonly TimeSpan StaleCheck = TimeSpan.FromDays(7);
    private static readonly TimeSpan RecentImportWindow = TimeSpan.FromDays(30);

    private readonly ILibraryDatabase _database;
    private readonly IDatabaseHealth _health;
    private readonly IIntegrityStore _integrity;
    private readonly IJobStore _jobs;
    private readonly IImportJournal _imports;
    private readonly ISourceService _sources;
    private readonly IClock _clock;

    public IntegrityOverviewService(ILibraryDatabase database, IDatabaseHealth health, IIntegrityStore integrity, IJobStore jobs, IImportJournal imports, ISourceService sources, IClock clock)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _integrity = integrity ?? throw new ArgumentNullException(nameof(integrity));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _imports = imports ?? throw new ArgumentNullException(nameof(imports));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<IntegrityOverview> GetAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        var recommendations = new List<Recommendation>();
        var backups = _health.ListBackups();
        var latestBackup = backups.Count > 0 ? backups[0] : null;
        if (_database.State != DatabaseState.Ready)
        {
            recommendations.Add(new("db.unavailable", HealthStatus.Error, [_database.FailureReason ?? string.Empty]));
            return new IntegrityOverview(HealthStatus.Error, null, null, latestBackup, HealthStatus.Unknown,
                new BlobHealthCounts(0, 0, 0, 0, 0, 0, 0, 0), null, null, null, 0, 0, 0, 0, recommendations);
        }

        var quick = await _health.GetLastReportAsync(DatabaseCheckLevel.Quick, cancellationToken).ConfigureAwait(false);
        var full = await _health.GetLastReportAsync(DatabaseCheckLevel.Full, cancellationToken).ConfigureAwait(false);
        var latest = new[] { quick, full }.Where(r => r is not null).OrderByDescending(r => r!.CheckedUtc).FirstOrDefault();
        var dbHealth = latest?.Status ?? HealthStatus.NotChecked;
        if (latest is null)
        {
            recommendations.Add(new("db.run-check", HealthStatus.NotChecked, []));
        }
        else
        {
            if (latest.Status == HealthStatus.Error)
            {
                recommendations.Add(new("db.errors", HealthStatus.Error, [latest.Findings.Count.ToString(CultureInfo.InvariantCulture)]));
            }

            if (latest.Findings.Any(f => f.Check == "search_index"))
            {
                recommendations.Add(new("db.rebuild-index", HealthStatus.Warning, []));
            }

            if (now - latest.CheckedUtc > StaleCheck)
            {
                recommendations.Add(new("db.check-stale", HealthStatus.Warning, [latest.CheckedUtc.ToString("O", CultureInfo.InvariantCulture)]));
            }
        }

        if (latestBackup is null || now - latestBackup.LastWriteUtc > StaleCheck)
        {
            recommendations.Add(new("db.create-backup", HealthStatus.Warning, []));
        }

        var blobs = await _integrity.GetBlobCountsAsync(cancellationToken).ConfigureAwait(false);
        var runs = await _integrity.GetRunsAsync(IntegrityTargets.Vault, 20, cancellationToken).ConfigureAwait(false);
        var lastRun = runs.Count > 0 ? runs[0] : null;
        var details = Parse(lastRun);
        var lastCompleted = runs.FirstOrDefault(r => Parse(r)?.Completed == true);
        var storage = StorageHealth(blobs, lastRun, details);
        if (blobs.Total > 0)
        {
            if (lastRun?.Result == HealthStatus.Unknown)
            {
                recommendations.Add(new("storage.unreachable", HealthStatus.Unknown, []));
            }

            if (blobs.Missing > 0)
            {
                recommendations.Add(new("storage.missing", HealthStatus.Error, [blobs.Missing.ToString(CultureInfo.InvariantCulture)]));
            }

            if (blobs.Corrupted + blobs.PathMismatch > 0)
            {
                recommendations.Add(new("storage.corrupted", HealthStatus.Error, [(blobs.Corrupted + blobs.PathMismatch).ToString(CultureInfo.InvariantCulture)]));
            }

            if (blobs.Inaccessible > 0)
            {
                recommendations.Add(new("storage.inaccessible", HealthStatus.Warning, [blobs.Inaccessible.ToString(CultureInfo.InvariantCulture)]));
            }

            if (blobs.NotVerified > 0)
            {
                recommendations.Add(new("storage.verify", HealthStatus.NotChecked, [blobs.NotVerified.ToString(CultureInfo.InvariantCulture)]));
            }
        }

        if (details?.UnregisteredFiles > 0)
        {
            recommendations.Add(new("storage.unregistered", HealthStatus.Warning, [details.UnregisteredFiles.ToString(CultureInfo.InvariantCulture)]));
        }

        var counts = await _jobs.CountAsync(cancellationToken).ConfigureAwait(false);
        var interruptedImports = (await _imports.GetRecentAsync(200, cancellationToken).ConfigureAwait(false))
            .Count(j => j.State == JobState.Interrupted && now - j.UpdatedUtc < RecentImportWindow);
        if (counts.Interrupted > 0)
        {
            recommendations.Add(new("jobs.interrupted", HealthStatus.Warning, [counts.Interrupted.ToString(CultureInfo.InvariantCulture)]));
        }

        if (counts.Failed > 0)
        {
            recommendations.Add(new("jobs.failed", HealthStatus.Warning, [counts.Failed.ToString(CultureInfo.InvariantCulture)]));
        }

        var offline = (await _sources.ListAsync(cancellationToken).ConfigureAwait(false))
            .Count(s => s.Source.Availability is AvailabilityStatus.Offline or AvailabilityStatus.Missing);
        if (offline > 0)
        {
            recommendations.Add(new("sources.offline", HealthStatus.Warning, [offline.ToString(CultureInfo.InvariantCulture)]));
        }

        return new IntegrityOverview(dbHealth, quick, full, latestBackup, storage, blobs, lastRun, details, lastCompleted?.CheckedUtc,
            counts.Interrupted, interruptedImports, counts.Failed, offline,
            recommendations.OrderByDescending(r => Rank(r.Severity)).ToArray());
    }

    /// <summary>Never "healthy" unless every blob was verified and the last run found nothing wrong.</summary>
    internal static HealthStatus StorageHealth(BlobHealthCounts blobs, IntegrityRun? lastRun, VaultRunDetails? details)
    {
        if (blobs.Total == 0)
        {
            return HealthStatus.NotChecked;
        }

        if (blobs.Missing + blobs.Corrupted + blobs.PathMismatch > 0)
        {
            return HealthStatus.Error;
        }

        if (lastRun?.Result == HealthStatus.Unknown)
        {
            return HealthStatus.Unknown;
        }

        if (blobs.Verified == 0)
        {
            return HealthStatus.NotChecked;
        }

        return blobs.NotVerified > 0 || blobs.Inaccessible > 0 || details?.UnregisteredFiles > 0 ? HealthStatus.Warning : HealthStatus.Healthy;
    }

    private static int Rank(HealthStatus status) => status switch
    {
        HealthStatus.Error => 4,
        HealthStatus.Unknown => 3,
        HealthStatus.Warning => 2,
        HealthStatus.NotChecked => 1,
        _ => 0,
    };

    private static VaultRunDetails? Parse(IntegrityRun? run)
    {
        if (run?.DetailsJson is not { } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<VaultRunDetails>(json, JobJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Queues routine maintenance at start-up when it is due, always at maintenance priority (user tasks run first and a
/// running maintenance job yields to them). Never deletes or repairs anything on its own.
/// </summary>
public sealed class MaintenancePlanner
{
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobs;
    private readonly IIntegrityStore _integrity;
    private readonly IDatabaseHealth _health;
    private readonly IClock _clock;

    private readonly ISearchIndexMaintenance? _searchIndex;

    private readonly Search.ContentIndexService? _content;

    private readonly IBackgroundHashingSettings? _hashing;

    private readonly IDuplicateCatalog? _duplicates;

    public MaintenancePlanner(IJobScheduler scheduler, IJobStore jobs, IIntegrityStore integrity, IDatabaseHealth health, IClock clock,
        ISearchIndexMaintenance? searchIndex = null, Search.ContentIndexService? content = null,
        IBackgroundHashingSettings? hashing = null, IDuplicateCatalog? duplicates = null)
    {
        _searchIndex = searchIndex;
        _content = content;
        _hashing = hashing;
        _duplicates = duplicates;
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        _integrity = integrity ?? throw new ArgumentNullException(nameof(integrity));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public static TimeSpan VaultInterval { get; } = TimeSpan.FromDays(7);

    public static TimeSpan CacheInterval { get; } = TimeSpan.FromDays(1);

    public static TimeSpan DatabaseInterval { get; } = TimeSpan.FromDays(1);

    /// <summary>Phase 19: background hashing (opt-in) runs at most this often.</summary>
    public static TimeSpan HashingInterval { get; } = TimeSpan.FromDays(1);

    /// <summary>Background verification reads at most this fast so the disk stays responsive.</summary>
    public const int MaintenanceThrottleMiBPerSecond = 64;

    public async Task<int> PlanAsync(CancellationToken cancellationToken = default)
    {
        var queued = 0;
        var now = _clock.UtcNow;
        if (await _health.GetLastReportAsync(DatabaseCheckLevel.Quick, cancellationToken).ConfigureAwait(false) is not { } quick
            || now - quick.CheckedUtc > DatabaseInterval)
        {
            queued += (await _scheduler.EnqueueAsync(JobRequests.CheckDatabase(JobPriority.Maintenance, DatabaseCheckLevel.Quick), cancellationToken).ConfigureAwait(false)).Created ? 1 : 0;
        }

        if (await _integrity.CountBlobsAsync(cancellationToken).ConfigureAwait(false) > 0
            && (await _integrity.GetLatestRunAsync(IntegrityTargets.Vault, cancellationToken).ConfigureAwait(false) is not { } run || now - run.CheckedUtc > VaultInterval))
        {
            queued += (await _scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.Maintenance, incremental: true, MaintenanceThrottleMiBPerSecond), cancellationToken).ConfigureAwait(false)).Created ? 1 : 0;
        }

        var lastCache = await _jobs.ListAsync(new JobListQuery { States = [JobState.Completed], Kind = JobKind.CacheMaintenance, Limit = 1 }, cancellationToken).ConfigureAwait(false);
        if (lastCache.Count == 0 || lastCache[0].FinishedUtc is not { } finished || now - finished > CacheInterval)
        {
            queued += (await _scheduler.EnqueueAsync(JobRequests.CacheMaintenance(), cancellationToken).ConfigureAwait(false)).Created ? 1 : 0;
        }

        // Phase 12: a library upgraded to schema 6 fills its name trigram table in the background (ADR-087); a full rebuild
        // that was cancelled or failed is queued again so full-text results do not stay incomplete. An active job with the
        // same dedup key (a running rebuild, or one resumed after a restart) is returned instead of a new one.
        if (_searchIndex is not null)
        {
            var state = await _searchIndex.GetStateAsync(cancellationToken).ConfigureAwait(false);
            var request = state.RebuildInProgress ? JobRequests.RebuildSearchIndex(JobPriority.Maintenance)
                : !state.TrigramReady ? JobRequests.BuildNameIndex()
                : null;
            if (request is not null)
            {
                queued += (await _scheduler.EnqueueAsync(request, cancellationToken).ConfigureAwait(false)).Created ? 1 : 0;
            }
        }

        // Phase 12: when the user turned content indexing on, catch up with files added or changed since the last run
        // (incremental: unchanged files are recognized by their stamp and not read again).
        if (_content is not null && await _content.QueueIfEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            queued++;
        }

        // Phase 19 (carried over from Phase 6): when the user turned background hashing on, candidates for duplicates are hashed at
        // maintenance priority (yielding to user work) at most once a day; nothing is queued while nothing needs a hash.
        if (_hashing is not null && _duplicates is not null && await _hashing.IsEnabledAsync(cancellationToken).ConfigureAwait(false)
            && (await _duplicates.CountHashCandidatesAsync(cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            var last = await _jobs.ListAsync(new JobListQuery { States = [JobState.Completed], Kind = JobKind.DuplicateAnalysis, Limit = 1 }, cancellationToken).ConfigureAwait(false);
            if (last.Count == 0 || last[0].FinishedUtc is not { } done || now - done > HashingInterval)
            {
                queued += (await _scheduler.EnqueueAsync(JobRequests.AnalyzeDuplicates(JobPriority.Maintenance), cancellationToken).ConfigureAwait(false)).Created ? 1 : 0;
            }
        }

        return queued;
    }
}
