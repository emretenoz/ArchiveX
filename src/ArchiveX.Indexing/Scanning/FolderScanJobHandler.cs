using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Indexing.Scanning;

public sealed record FolderScanSummary(string Outcome, long FilesSeen, long Added, long Updated, long Moved, long MarkedMissing, long MarkedInaccessible, long Errors, long DurationMs);

/// <summary>
/// Runs a non-destructive reconciliation scan as a durable job. The scan is idempotent (batches commit as they go and
/// nothing is marked missing until a full walk completes), so an interrupted scan simply runs again. Not pausable: a
/// "paused" walk would have to start over anyway, so the honest control is cancel.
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

    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = false, Resume = ResumePolicy.Automatic, DefaultMaxAttempts = 2 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return [JobLocks.Source(JobJson.Deserialize<FolderScanPayload>(job.PayloadJson, "payload").SourceId)];
    }

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<FolderScanPayload>();
        var result = await _scanner.ScanAsync(payload.SourceId,
            new SyncProgress(p => context.ReportProgress(new JobProgress(p.FilesSeen, null, 0, null, p.CurrentDirectory))),
            context.CancellationToken).ConfigureAwait(false);
        if (result.Outcome == ScanOutcome.Cancelled)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException("The scan was cancelled.");
        }

        var summary = new FolderScanSummary(result.Outcome.ToString(), result.FilesSeen, result.Added, result.Updated, result.Moved,
            result.MarkedMissing, result.MarkedInaccessible, result.ErrorCount, (long)result.Duration.TotalMilliseconds);
        var activityResult = result.Outcome switch
        {
            ScanOutcome.Completed => ActivityResult.Succeeded,
            _ => ActivityResult.Warning,
        };
        var text = result.Outcome switch
        {
            ScanOutcome.SourceOffline => "The folder's drive is not connected; nothing was changed in the catalog.",
            ScanOutcome.SourceMissing => "The folder was not found; its files are marked missing (nothing was deleted).",
            _ => $"{result.FilesSeen} file(s) seen, {result.Added} added, {result.Updated} updated, {result.Moved} moved, " +
                 $"{result.MarkedMissing} missing, {result.ErrorCount} error(s).",
        };
        var inv = CultureInfo.InvariantCulture;
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Scan, activityResult, "scan." + result.Outcome.ToString().ToLowerInvariant(),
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

    private sealed class SyncProgress(Action<ScanProgress> report) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => report(value);
    }
}
