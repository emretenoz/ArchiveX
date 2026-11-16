using System.Diagnostics;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Integrity;

/// <summary>Resume point and running totals (so a paused or interrupted run continues counting where it stopped).</summary>
public sealed record BlobVerificationCheckpoint
{
    public string? AfterHash { get; init; }

    public DateTimeOffset StartedUtc { get; init; }

    public long ElapsedMsBefore { get; init; }

    public int Checked { get; init; }

    public int Skipped { get; init; }

    public int Verified { get; init; }

    public int Missing { get; init; }

    public int Inaccessible { get; init; }

    public int Corrupted { get; init; }

    public int PathMismatch { get; init; }

    public long BytesRead { get; init; }
}

/// <summary>
/// Verifies every managed blob (keyset pages of 100, bounded memory), stores each result, then looks for files in the
/// vault that no catalog row describes. Pausable and resumable at checkpoints. A disconnected vault stops the run with
/// an "unknown" result — no blob is ever marked missing because its drive is absent.
/// </summary>
public sealed class BlobVerificationJobHandler : IJobHandler
{
    private const int PageSize = 100;
    private const int UnregisteredSampleLimit = 20;

    private readonly IIntegrityStore _store;
    private readonly IManagedStorageLocation _location;
    private readonly ManagedBlobVerifier _verifier;
    private readonly IActivityLog _activity;
    private readonly IClock _clock;
    private readonly ILogger<BlobVerificationJobHandler> _logger;

    public BlobVerificationJobHandler(IIntegrityStore store, IManagedStorageLocation location, ManagedBlobVerifier verifier, IActivityLog activity, IClock clock, ILogger<BlobVerificationJobHandler> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JobKind Kind => JobKind.BlobVerification;

    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var payload = string.IsNullOrWhiteSpace(context.Job.PayloadJson) ? new BlobVerificationPayload() : context.ReadPayload<BlobVerificationPayload>();
        var cp = context.ReadCheckpoint<BlobVerificationCheckpoint>() ?? new BlobVerificationCheckpoint { StartedUtc = _clock.UtcNow };
        var throttle = payload.ThrottleMiBPerSecond is > 0 and var mib ? mib * 1024L * 1024 : (long?)null;
        var recentCutoff = _clock.UtcNow - TimeSpan.FromDays(Math.Clamp(payload.RecentDays, 1, 3650));
        var watch = Stopwatch.StartNew();

        var vault = new VaultLayout(await _location.GetRootAsync(ct).ConfigureAwait(false));
        var counts = await _store.GetBlobCountsAsync(ct).ConfigureAwait(false);
        if (counts.Total > 0 && !ManagedBlobVerifier.IsReachable(vault))
        {
            await GiveUpIfLastAttemptAsync(context, cp, payload, watch).ConfigureAwait(false);
            throw new JobFailedException("vault.unavailable", "The vault folder is not reachable. Connect the drive that holds it and try again.", transient: true);
        }

        var results = new List<BlobCheckResult>(PageSize);
        var afterHash = cp.AfterHash;
        try
        {
            while (true)
            {
                var page = await _store.GetBlobsAsync(afterHash, PageSize, ct).ConfigureAwait(false);
                if (page.Count == 0)
                {
                    break;
                }

                foreach (var blob in page)
                {
                    ct.ThrowIfCancellationRequested();
                    if (payload.Incremental && blob.Status == BlobVerificationStatus.Verified && blob.LastVerifiedUtc >= recentCutoff)
                    {
                        cp = cp with { Skipped = cp.Skipped + 1 };
                    }
                    else
                    {
                        var before = cp.BytesRead;
                        var result = await _verifier.VerifyAsync(vault, blob, throttle,
                            b => context.ReportProgress(Progress(cp, counts, before + b)), ct).ConfigureAwait(false);
                        results.Add(result);
                        cp = Count(cp, result.Status, result.Status == BlobVerificationStatus.Verified ? blob.SizeBytes : 0);
                        if (result.Status.IsProblem())
                        {
                            _logger.LogWarning("Blob {Hash}: {Status} ({Detail})", blob.Hash, result.Status, result.Detail);
                        }
                    }

                    afterHash = blob.Hash.Value;
                    if (context.CheckpointDue)
                    {
                        await SaveAsync(context, results, cp with { AfterHash = afterHash, ElapsedMsBefore = cp.ElapsedMsBefore + watch.ElapsedMilliseconds }, counts, ct).ConfigureAwait(false);
                    }
                }

                await SaveAsync(context, results, cp with { AfterHash = afterHash, ElapsedMsBefore = cp.ElapsedMsBefore + watch.ElapsedMilliseconds }, counts, ct).ConfigureAwait(false);
            }
        }
        catch (VaultUnavailableException ex)
        {
            await _store.SaveBlobResultsAsync(results, CancellationToken.None).ConfigureAwait(false);
            await GiveUpIfLastAttemptAsync(context, cp, payload, watch).ConfigureAwait(false);
            throw new JobFailedException("vault.unavailable", ex.Message + " Progress was saved; the check continues where it stopped.", transient: true, ex);
        }

        var extras = await InspectVaultFolderAsync(vault, ct).ConfigureAwait(false);
        var details = Details(cp, payload, watch) with
        {
            Completed = true,
            Total = counts.Total,
            UnregisteredFiles = extras.Unregistered,
            UnregisteredSamples = extras.Samples,
            QuarantinedFiles = extras.Quarantined,
            StagingFiles = extras.Staging,
        };
        var health = details.Problems > 0 ? HealthStatus.Error : details.UnregisteredFiles > 0 ? HealthStatus.Warning : HealthStatus.Healthy;
        await _store.RecordRunAsync(new NewIntegrityRun(IntegrityTargets.Vault, health, cp.StartedUtc, JobJson.Serialize(details)) { JobId = context.Job.Id },
            CancellationToken.None).ConfigureAwait(false);

        var summary = $"{details.Verified} verified, {details.Missing} missing, {details.Inaccessible} inaccessible, {details.Corrupted} corrupted" +
            (details.SkippedRecentlyVerified > 0 ? $", {details.SkippedRecentlyVerified} skipped (verified recently)" : string.Empty) +
            (details.UnregisteredFiles > 0 ? $", {details.UnregisteredFiles} unregistered file(s) in the vault" : string.Empty) + ".";
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Integrity,
            health switch { HealthStatus.Healthy => ActivityResult.Succeeded, HealthStatus.Warning => ActivityResult.Warning, _ => ActivityResult.Failed },
            "integrity.vault.completed", "Managed storage verification finished: " + summary)
        {
            JobId = context.Job.Id,
            Arguments =
            [
                details.Verified.ToString(System.Globalization.CultureInfo.InvariantCulture),
                details.Problems.ToString(System.Globalization.CultureInfo.InvariantCulture),
                details.UnregisteredFiles.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ],
        }, CancellationToken.None).ConfigureAwait(false);

        context.ReportProgress(Progress(cp, counts, cp.BytesRead) with { ItemsDone = counts.Total });
        return new JobOutcome(JobJson.Serialize(details), summary);
    }

    private static JobProgress Progress(BlobVerificationCheckpoint cp, BlobHealthCounts counts, long bytes) =>
        new(cp.Checked + cp.Skipped, counts.Total, bytes, counts.TotalBytes);

    private async Task SaveAsync(JobContext context, List<BlobCheckResult> results, BlobVerificationCheckpoint cp, BlobHealthCounts counts, CancellationToken ct)
    {
        // Results first, then the checkpoint: a crash in between re-checks a few blobs, never skips one.
        await _store.SaveBlobResultsAsync(results, CancellationToken.None).ConfigureAwait(false);
        results.Clear();
        await context.CheckpointAsync(cp, Progress(cp, counts, cp.BytesRead)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private static BlobVerificationCheckpoint Count(BlobVerificationCheckpoint cp, BlobVerificationStatus status, long bytes)
    {
        cp = cp with { Checked = cp.Checked + 1, BytesRead = cp.BytesRead + bytes };
        return status switch
        {
            BlobVerificationStatus.Verified => cp with { Verified = cp.Verified + 1 },
            BlobVerificationStatus.Missing => cp with { Missing = cp.Missing + 1 },
            BlobVerificationStatus.Inaccessible => cp with { Inaccessible = cp.Inaccessible + 1 },
            BlobVerificationStatus.PathMismatch => cp with { PathMismatch = cp.PathMismatch + 1 },
            _ => cp with { Corrupted = cp.Corrupted + 1 },
        };
    }

    private static VaultRunDetails Details(BlobVerificationCheckpoint cp, BlobVerificationPayload payload, Stopwatch watch) => new()
    {
        Incremental = payload.Incremental,
        Checked = cp.Checked,
        SkippedRecentlyVerified = cp.Skipped,
        Verified = cp.Verified,
        Missing = cp.Missing,
        Inaccessible = cp.Inaccessible,
        Corrupted = cp.Corrupted,
        PathMismatch = cp.PathMismatch,
        BytesRead = cp.BytesRead,
        DurationMs = cp.ElapsedMsBefore + watch.ElapsedMilliseconds,
    };

    /// <summary>On the final attempt, records an "unknown" run so the Integrity Center never shows stale data as current.</summary>
    private async Task GiveUpIfLastAttemptAsync(JobContext context, BlobVerificationCheckpoint cp, BlobVerificationPayload payload, Stopwatch watch)
    {
        if (context.Job.Attempt < context.Job.MaxAttempts)
        {
            return;
        }

        var details = Details(cp, payload, watch) with { Completed = false, VaultReachable = false };
        await _store.RecordRunAsync(new NewIntegrityRun(IntegrityTargets.Vault, HealthStatus.Unknown, cp.StartedUtc, JobJson.Serialize(details)) { JobId = context.Job.Id },
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Counts files in the vault that the catalog does not describe. Read-only: nothing is moved or deleted.</summary>
    private async Task<(int Unregistered, IReadOnlyList<string> Samples, int Quarantined, int Staging)> InspectVaultFolderAsync(VaultLayout vault, CancellationToken ct)
    {
        var unregistered = 0;
        var samples = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        if (Directory.Exists(vault.Blobs))
        {
            var batch = new List<string>(500);
            var relative = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(vault.Blobs, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                var rel = Path.GetRelativePath(vault.Root, file).Replace('\\', '/');
                if (!ContentHash.TryParse(name, out var hash) || !string.Equals(hash.Value, name, StringComparison.Ordinal)
                    || !string.Equals(Domain.Library.ManagedBlob.RelativePathFor(hash), rel, StringComparison.Ordinal))
                {
                    unregistered++;
                    AddSample(samples, rel);
                    continue;
                }

                batch.Add(hash.Value);
                relative[hash.Value] = rel;
                if (batch.Count == 500)
                {
                    unregistered += await CountUnregisteredAsync(batch, relative, samples, ct).ConfigureAwait(false);
                }
            }

            unregistered += await CountUnregisteredAsync(batch, relative, samples, ct).ConfigureAwait(false);
        }

        var quarantined = Directory.Exists(vault.Quarantine) ? Directory.EnumerateFiles(vault.Quarantine, "*", options).Count() : 0;
        var staging = Directory.Exists(vault.Staging) ? Directory.EnumerateFiles(vault.Staging, "*", options).Count() : 0;
        return (unregistered, samples, quarantined, staging);
    }

    private async Task<int> CountUnregisteredAsync(List<string> batch, Dictionary<string, string> relative, List<string> samples, CancellationToken ct)
    {
        if (batch.Count == 0)
        {
            return 0;
        }

        var registered = await _store.FindRegisteredAsync(batch, ct).ConfigureAwait(false);
        var count = 0;
        foreach (var hash in batch.Where(h => !registered.Contains(h)))
        {
            count++;
            AddSample(samples, relative[hash]);
        }

        batch.Clear();
        relative.Clear();
        return count;
    }

    private static void AddSample(List<string> samples, string relative)
    {
        if (samples.Count < UnregisteredSampleLimit)
        {
            samples.Add(relative);
        }
    }
}
