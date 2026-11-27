using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Storage.FileOperations;

/// <summary>
/// Runs an approved file operation as a durable job (ADR-143). It holds the scan lock of every source folder the plan reads or
/// writes, so a scan never reconciles a folder while files move in or out of it, and the global file-operation lock, so two plans never
/// race for the same destination name. After an unexpected end it waits for the user (Resume or Roll back on the Operations page):
/// the drive may be gone, and moving files is the user's decision.
/// </summary>
public sealed class FileOperationJobHandler : IJobHandler
{
    private readonly FileOperationExecutor _executor;

    public FileOperationJobHandler(FileOperationExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public JobKind Kind => JobKind.FileOperation;

    public JobTraits Traits { get; } = new(JobResourceClass.Disk)
    {
        CanPause = true,
        Resume = ResumePolicy.UserDecision,
        DefaultMaxAttempts = 1,
    };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var keys = new List<string> { FileOperationJobs.LockKey };
        try
        {
            var payload = JobJson.Deserialize<FileOperationPayload>(job.PayloadJson, "payload");
            keys.AddRange(payload.SourceIds.Select(JobLocks.Source));
        }
        catch (JobFailedException)
        {
            // An unreadable payload fails in ExecuteAsync; the global lock alone is enough until then.
        }

        return keys;
    }

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var payload = context.ReadPayload<FileOperationPayload>();
        var counts = await _executor.RunAsync(payload.OperationId, context.ReportProgress,
            async p =>
            {
                if (context.CheckpointDue)
                {
                    await context.CheckpointAsync(new { }, p).ConfigureAwait(false);
                }
            },
            context.CancellationToken).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(counts),
            $"{counts.Succeeded:N0} done, {counts.Skipped:N0} skipped, {counts.Failed:N0} failed, {counts.SourceKept:N0} kept the original, {counts.Blocked:N0} need review");
    }
}
