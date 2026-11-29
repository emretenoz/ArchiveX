using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Indexing.Scanning;

public sealed record FolderScanSummary(string Outcome, long FilesSeen, long Added, long Updated, long Moved, long MarkedMissing, long MarkedInaccessible, long Errors, long DurationMs)
{
    public long Relocated { get; init; }

    public bool Disconnected { get; init; }

    public bool Resumed { get; init; }
}

/// <summary>
/// Runs a non-destructive reconciliation scan as a durable job. The scan is idempotent (batches commit as they go and
/// nothing is marked missing until a full walk completes), so an interrupted scan simply runs again. Phase 15: pausable — the walk
/// saves a checkpoint (folders still to list, rename candidates) at most every 2 s after its batches committed, and a resumed or
/// restarted job continues from it with the same scan number.
/// </summary>
public sealed class FolderScanJobHandler : IJobHandler
{
    private readonly IFolderScanner _scanner;
    private readonly IActivityLog _activity;

    public FolderScanJobHandler(IFolderScanner scanner, IActivityLog activity)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
    }

    public JobKind Kind => JobKind.FolderScan;

    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 2 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return [JobLocks.Source(JobJson.Deserialize<FolderScanPayload>(job.PayloadJson, "payload").SourceId)];
    }

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<FolderScanPayload>();
        JobProgress Progress(ScanProgress p) => new(p.FilesSeen, null, 0, null, p.CurrentDirectory);
        var last = new ScanProgress(0, 0, null);
        var result = await _scanner.RunAsync(payload.SourceId, new ScanControl
        {
            Progress = new SyncProgress(p =>
            {
                last = p;
                context.ReportProgress(Progress(p));
            }),
            ResumeFrom = context.ReadCheckpoint<ScanCheckpoint>(),
            SaveCheckpoint = checkpoint => context.CheckpointAsync(checkpoint, Progress(last)),
        }, context.CancellationToken).ConfigureAwait(false);
        if (result.Outcome == ScanOutcome.Cancelled)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException("The scan was cancelled.");
        }

        var summary = new FolderScanSummary(result.Outcome.ToString(), result.FilesSeen, result.Added, result.Updated, result.Moved,
            result.MarkedMissing, result.MarkedInaccessible, result.ErrorCount, (long)result.Duration.TotalMilliseconds)
        {
            Relocated = result.Relocated,
            Disconnected = result.DisconnectedDuringScan,
            Resumed = result.Resumed,
        };
        var activityResult = result.Outcome switch
        {
            ScanOutcome.Completed => ActivityResult.Succeeded,
            _ => ActivityResult.Warning,
        };
        var text = result.Outcome switch
        {
            ScanOutcome.SourceOffline when result.DisconnectedDuringScan => "The folder's storage disconnected during the scan; nothing was marked missing.",
            ScanOutcome.SourceOffline => "The folder's drive is not connected; nothing was changed in the catalog.",
            ScanOutcome.SourceMissing => "The folder was not found; its files are marked missing (nothing was deleted).",
            ScanOutcome.IdentityMismatch => "A different drive or folder answers at this path; nothing was scanned. Confirm the folder on the Referenced Folders page.",
            ScanOutcome.SourceInaccessible => "Access to the folder was denied; its files are marked inaccessible (nothing was deleted).",
            ScanOutcome.SourceRemoved => "The folder was removed from ArchiveX; nothing was scanned.",
            _ => $"{result.FilesSeen} file(s) seen, {result.Added} added, {result.Updated} updated, {result.Moved} moved, " +
                 $"{result.MarkedMissing} missing, {result.ErrorCount} error(s).",
        };
        var inv = CultureInfo.InvariantCulture;
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Scan, activityResult, "scan." + KindOf(result),
            $"Scan of {context.Job.Subject ?? "a folder"}: {text}")
        {
            JobId = context.Job.Id,
            Arguments =
            [
                context.Job.Subject ?? string.Empty,
                result.FilesSeen.ToString(inv),
                result.Added.ToString(inv),
                result.Updated.ToString(inv),
                result.MarkedMissing.ToString(inv),
                result.ErrorCount.ToString(inv),
            ],
            ErrorDetails = result.Errors.Count == 0 ? null : string.Join("\n", result.Errors.Take(10).Select(e => $"{e.Path}: {e.Message}")),
        }, CancellationToken.None).ConfigureAwait(false);

        context.ReportProgress(new JobProgress(result.FilesSeen, result.FilesSeen, 0, null, null));
        return new JobOutcome(JobJson.Serialize(summary), text);
    }

    private static string KindOf(ScanResult result) => result.Outcome switch
    {
        ScanOutcome.SourceOffline when result.DisconnectedDuringScan => "disconnected",
        ScanOutcome.IdentityMismatch => "identitymismatch",
        ScanOutcome.SourceInaccessible => "sourceinaccessible",
        _ => result.Outcome.ToString().ToLowerInvariant(),
    };

    private sealed class SyncProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }
}

/// <summary>
/// Phase 15 (ADR-111): moves the items of a folder removed with its catalogued files to Trash, 1,000 per transaction. Idempotent
/// (only items still untrashed are touched), so an interrupted run continues automatically. Never touches a file.
/// </summary>
public sealed class SourceRemovalJobHandler : IJobHandler
{
    private const int Batch = 1_000;

    private readonly ISourceStateStore _states;
    private readonly ISourceService _sources;
    private readonly IActivityLog _activity;

    public SourceRemovalJobHandler(ISourceStateStore states, ISourceService sources, IActivityLog activity)
    {
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
    }

    public JobKind Kind => JobKind.SourceRemoval;

    public JobTraits Traits { get; } = new(JobResourceClass.Cpu) { CanPause = true, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 3 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return [JobLocks.Source(JobJson.Deserialize<SourceRemovalPayload>(job.PayloadJson, "payload").SourceId)];
    }

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<SourceRemovalPayload>();
        // Check #2 safety re-audit (round 4, 033): a removal held after a database restore lets the user keep the folder by adding it
        // again. A removal resumed after that has nothing to do; it used to fail ("The folder is not being removed").
        if (await _sources.GetAsync(payload.SourceId, context.CancellationToken).ConfigureAwait(false) is not { IsRemoved: true })
        {
            const string kept = "The folder is no longer being removed (it was added again); nothing was moved to Trash. Files untouched.";
            return new JobOutcome(JobJson.Serialize(new { trashed = 0, kept = 0, notRemoved = true }), kept);
        }

        var preview = await _states.PreviewRemovalAsync(payload.SourceId, context.CancellationToken).ConfigureAwait(false);
        long trashed = 0;
        while (true)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var n = await _states.RemoveBatchAsync(payload.SourceId, Batch, context.CancellationToken).ConfigureAwait(false);
            trashed += n;
            context.ReportProgress(new JobProgress(trashed, preview.ItemsToTrash, 0, null));
            if (n < Batch)
            {
                break;
            }
        }

        var inv = CultureInfo.InvariantCulture;
        var text = $"{trashed} item(s) moved to Trash; {preview.ItemsWithOtherCopies} item(s) kept their other copies. Files untouched.";
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Source, ActivityResult.Succeeded, "source.removalcompleted",
            $"Folder {context.Job.Subject} removed: {text}")
        {
            JobId = context.Job.Id,
            Arguments = [context.Job.Subject ?? string.Empty, trashed.ToString(inv), preview.ItemsWithOtherCopies.ToString(inv)],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(new { trashed, kept = preview.ItemsWithOtherCopies }), text);
    }
}
