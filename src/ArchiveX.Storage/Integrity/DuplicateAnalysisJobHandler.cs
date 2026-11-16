using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Integrity;

public sealed record DuplicateAnalysisCheckpoint
{
    public long? AfterSize { get; init; }

    public Guid? AfterLocationId { get; init; }

    public long Hashed { get; init; }

    public long Skipped { get; init; }

    public long BytesHashed { get; init; }

    public long InitialTotal { get; init; }

    public long InitialBytes { get; init; }
}

/// <summary>
/// User-initiated duplicate analysis. Only referenced files whose size equals another physical copy are hashed (size is a
/// candidate filter, never proof); each is read once, read-only (<see cref="FileShare.Read"/>), and the hash is kept only if
/// the file did not change while it was read. Files that are offline, online-only (cloud placeholders), links, locked or
/// changed since the last scan are skipped and reported — never opened against the user's wishes, never modified.
/// </summary>
public sealed class DuplicateAnalysisJobHandler : IJobHandler
{
    private const int PageSize = 200;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    private readonly IDuplicateCatalog _catalog;
    private readonly IContentHasher _hasher;
    private readonly IActivityLog _activity;
    private readonly IClock _clock;
    private readonly ILogger<DuplicateAnalysisJobHandler> _logger;

    public DuplicateAnalysisJobHandler(IDuplicateCatalog catalog, IContentHasher hasher, IActivityLog activity, IClock clock, ILogger<DuplicateAnalysisJobHandler> logger)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JobKind Kind => JobKind.DuplicateAnalysis;

    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var cp = context.ReadCheckpoint<DuplicateAnalysisCheckpoint>();
        if (cp is null)
        {
            var (count, bytes) = await _catalog.CountHashCandidatesAsync(ct).ConfigureAwait(false);
            cp = new DuplicateAnalysisCheckpoint { InitialTotal = count, InitialBytes = bytes };
        }

        var pending = new List<LocationHash>(PageSize);
        while (true)
        {
            var after = cp.AfterSize is { } s && cp.AfterLocationId is { } id ? new CandidateCursor(s, id) : null;
            var page = await _catalog.GetHashCandidatesAsync(after, PageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var candidate in page)
            {
                ct.ThrowIfCancellationRequested();
                var start = cp.BytesHashed;
                var hash = await TryHashAsync(context, candidate,
                    new SyncProgress(b => context.ReportProgress(Progress(cp, start + b))), ct).ConfigureAwait(false);
                cp = hash is null
                    ? cp with { Skipped = cp.Skipped + 1 }
                    : cp with { Hashed = cp.Hashed + 1, BytesHashed = cp.BytesHashed + candidate.SizeBytes };
                if (hash is not null)
                {
                    pending.Add(hash);
                }

                cp = cp with { AfterSize = candidate.SizeBytes, AfterLocationId = candidate.LocationId };
                if (context.CheckpointDue)
                {
                    await SaveAsync(context, pending, cp).ConfigureAwait(false);
                }
            }

            await SaveAsync(context, pending, cp).ConfigureAwait(false);
        }

        var summary = await _catalog.GetSummaryAsync(CancellationToken.None).ConfigureAwait(false);
        var text = $"{summary.Groups} group(s) of identical files, {summary.ExtraCopies} extra copies using {summary.ExtraBytes} bytes; " +
            $"{cp.Hashed} file(s) hashed, {cp.Skipped} skipped.";
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Duplicates, cp.Skipped > 0 ? ActivityResult.Warning : ActivityResult.Succeeded,
            "duplicates.completed", "Duplicate analysis finished: " + text)
        {
            JobId = context.Job.Id,
            Arguments =
            [
                summary.Groups.ToString(CultureInfo.InvariantCulture),
                summary.ExtraBytes.ToString(CultureInfo.InvariantCulture),
                cp.Hashed.ToString(CultureInfo.InvariantCulture),
                cp.Skipped.ToString(CultureInfo.InvariantCulture),
            ],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { summary.Groups, summary.ExtraCopies, summary.ExtraBytes, cp.Hashed, cp.Skipped, cp.BytesHashed }), text);
    }

    private static JobProgress Progress(DuplicateAnalysisCheckpoint cp, long bytes) =>
        new(cp.Hashed + cp.Skipped, Math.Max(cp.InitialTotal, cp.Hashed + cp.Skipped), bytes, Math.Max(cp.InitialBytes, bytes));

    private async Task SaveAsync(JobContext context, List<LocationHash> pending, DuplicateAnalysisCheckpoint cp)
    {
        // Hashes first, then the checkpoint: after a crash a few files are hashed again, none is skipped silently.
        await _catalog.SaveHashesAsync(pending, CancellationToken.None).ConfigureAwait(false);
        pending.Clear();
        await context.CheckpointAsync(cp, Progress(cp, cp.BytesHashed)).ConfigureAwait(false);
    }

    private async Task<LocationHash?> TryHashAsync(JobContext context, HashCandidate candidate, IProgress<long> progress, CancellationToken ct)
    {
        string? skip;
        try
        {
            var info = new FileInfo(candidate.Path);
            if (!info.Exists)
            {
                var root = Path.GetPathRoot(candidate.Path);
                skip = string.IsNullOrEmpty(root) || !Directory.Exists(root)
                    ? "skip.offline:The drive is not connected."
                    : "skip.missing:The file is no longer there; rescan its folder.";
            }
            else if ((info.Attributes & (FileAttributes.Offline | RecallOnDataAccess | RecallOnOpen)) != 0)
            {
                skip = "skip.online-only:Online-only (cloud) file; not downloaded for hashing.";
            }
            else if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                skip = "skip.link:Links are not followed.";
            }
            else if (info.Length != candidate.SizeBytes || !SameTime(info.LastWriteTimeUtc, candidate.LastWriteUtc))
            {
                skip = "skip.changed:The file changed since the last scan; rescan its folder first.";
            }
            else
            {
                var hash = await _hasher.ComputeFileAsync(candidate.Path, progress, ct).ConfigureAwait(false);
                info.Refresh();
                if (!info.Exists || info.Length != candidate.SizeBytes || !SameTime(info.LastWriteTimeUtc, candidate.LastWriteUtc))
                {
                    skip = "skip.changed:The file changed while it was being read; its hash was discarded.";
                }
                else
                {
                    return new LocationHash(candidate.LocationId, hash, candidate.SizeBytes, candidate.LastWriteUtc, _clock.UtcNow);
                }
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            skip = "skip.access-denied:" + ex.Message;
        }
        catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
        {
            skip = ((ex.HResult & 0xFFFF) is 32 or 33 ? "skip.locked:" : "skip.io:") + ex.Message;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            skip = "skip.missing:" + ex.Message;
        }

        var separator = skip.IndexOf(':', StringComparison.Ordinal);
        _logger.LogInformation("Duplicate analysis skipped {Path}: {Reason}", candidate.Path, skip);
        await context.RecordItemErrorAsync(skip[..separator], skip[(separator + 1)..], candidate.Path).ConfigureAwait(false);
        return null;
    }

    private static bool SameTime(DateTime fileUtc, DateTimeOffset? recorded) =>
        recorded is { } r && new DateTimeOffset(DateTime.SpecifyKind(fileUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds() == r.ToUnixTimeMilliseconds();

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
