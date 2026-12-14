using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Application.FileOperations;

/// <summary>Payload of a <see cref="JobKind.FileOperation"/> job: the approved plan and the source folders whose scans it excludes.</summary>
public sealed record FileOperationPayload(Guid OperationId, IReadOnlyList<Guid> SourceIds);

public static class FileOperationJobs
{
    /// <summary>Only one file operation runs at a time (ADR-143): no two plans ever race for the same destination name.</summary>
    public const string LockKey = "file-operations";

    public static string DedupKey(Guid operationId) => "file-operation:" + operationId.ToString("D");

    public static JobRequest Execute(Guid operationId, IReadOnlyList<Guid> sourceIds, string subject) =>
        new(JobKind.FileOperation, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new FileOperationPayload(operationId, sourceIds)),
            DedupKey = DedupKey(operationId),
            Subject = subject,
            MaxAttempts = 1, // a failure is reported, never retried behind the user's back; Resume continues from the journal
        };
}

/// <summary>Plan → preview → approve → execute → verify → record (ADR-143). The only way the UI changes files on disk.</summary>
public sealed class FileOperationService : IFileOperationService
{
    private readonly FileOperationPlanner _planner;
    private readonly IFileOperationStore _store;
    private readonly IJobScheduler _scheduler;

    private readonly Sources.SourceStorageService? _storage;

    public FileOperationService(FileOperationPlanner planner, IFileOperationStore store, IJobScheduler scheduler, Sources.SourceStorageService? storage = null)
    {
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _storage = storage;
    }

    public async Task<FileOperationPlan> PlanAsync(FileOperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request is { Kind: FileOperationKind.Undo, UndoOf: { } undoOf })
        {
            // An undo preview that was closed without an answer (for example the app was closed) never ran; it makes way for a new one.
            await _store.DiscardPlannedReversalAsync(undoOf, cancellationToken).ConfigureAwait(false);
        }

        var plan = await _planner.PlanAsync(request, cancellationToken).ConfigureAwait(false);
        if (_storage is not null && await AnyStorageChangedAsync(plan, cancellationToken).ConfigureAwait(false))
        {
            // Check #2 (CHECK2-020): the plan was made from the stored folder states, which the monitor refreshes only every few minutes.
            // The folders it touches were probed now; one of them is no longer the registered, reachable storage (for example another
            // medium behind the same drive letter), so the plan is made again from the fresh states and those rows are skipped.
            plan = await _planner.PlanAsync(request, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await _store.SavePlanAsync(plan, cancellationToken).ConfigureAwait(false);
        }
        catch (DuplicateReversalException ex)
        {
            throw new FileOperationPlanException(PlanProblem.AlreadyUndone, ex.Message);
        }

        return plan;
    }

    public async Task<Guid> ApproveAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var record = await _store.GetAsync(operationId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The plan no longer exists.");
        if (!await _store.ApproveAsync(operationId, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The plan was already approved or discarded.");
        }

        var sourceIds = await SourceIdsAsync(operationId, record, cancellationToken).ConfigureAwait(false);
        var job = (await _scheduler.EnqueueAsync(FileOperationJobs.Execute(operationId, sourceIds, SubjectOf(record)), cancellationToken).ConfigureAwait(false)).Job;
        await _store.SetJobAsync(operationId, job.Id, cancellationToken).ConfigureAwait(false);
        return job.Id;
    }

    private async Task<bool> AnyStorageChangedAsync(FileOperationPlan plan, CancellationToken cancellationToken)
    {
        var ids = plan.Items.Where(i => i.Action != OperationItemAction.Skip).Select(i => i.SourceSourceId)
            .Append(plan.DestinationSourceId).Concat(plan.Items.Select(i => i.DestinationSourceId))
            .OfType<Guid>().Distinct().ToList();
        var changed = false;
        foreach (var id in ids)
        {
            var outcome = await _storage!.CheckAsync(id, queueScanOnReconnect: false, cancellationToken).ConfigureAwait(false);
            changed |= outcome is { Check.CanScan: false } || outcome?.RelocatedTo is not null;
        }

        return changed;
    }

    public Task<bool> DiscardAsync(Guid operationId, CancellationToken cancellationToken = default) =>
        _store.DiscardAsync(operationId, cancellationToken);

    public async Task<bool> RollBackAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        if (!await _store.RequestRollbackAsync(operationId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return await ResumeAsync(operationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ResumeAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var record = await _store.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (record is { State: FileOperationState.Approved, JobId: null })
        {
            // Check #2 (CHECK2-034): approval, enqueue and recording the job are separate transactions. An operation approved without a
            // recorded job (a failure in between) gets its job now; the dedup key returns a job that was queued but not recorded.
            var sourceIds = await SourceIdsAsync(operationId, record, cancellationToken).ConfigureAwait(false);
            var queued = (await _scheduler.EnqueueAsync(FileOperationJobs.Execute(operationId, sourceIds, SubjectOf(record)), cancellationToken).ConfigureAwait(false)).Job;
            await _store.SetJobAsync(operationId, queued.Id, cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (record is not { State: FileOperationState.Approved, JobId: { } jobId })
        {
            return false;
        }

        // A paused or interrupted job resumes; a failed or cancelled one is retried (the journal makes both safe).
        return await _scheduler.ResumeAsync(jobId, cancellationToken).ConfigureAwait(false)
            || await _scheduler.RetryAsync(jobId, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<FileOperationRecord>> ListAsync(int limit = 100, CancellationToken cancellationToken = default) =>
        _store.ListAsync(Math.Clamp(limit, 1, 1000), cancellationToken);

    public Task<FileOperationRecord?> GetAsync(Guid operationId, CancellationToken cancellationToken = default) =>
        _store.GetAsync(operationId, cancellationToken);

    public Task<IReadOnlyList<OperationItemRecord>> GetItemsAsync(Guid operationId, int afterSeq = -1, int limit = 500, CancellationToken cancellationToken = default) =>
        _store.GetItemsAsync(operationId, afterSeq, Math.Clamp(limit, 1, 5000), unfinishedOnly: false, cancellationToken);

    private async Task<IReadOnlyList<Guid>> SourceIdsAsync(Guid operationId, FileOperationRecord record, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid>();
        if (record.DestinationSourceId is { } d)
        {
            ids.Add(d);
        }

        var after = -1;
        while (true)
        {
            var page = await _store.GetItemsAsync(operationId, after, 2000, unfinishedOnly: false, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            foreach (var row in page)
            {
                if (row.Action != OperationItemAction.Skip && row.SourceSourceId is { } s)
                {
                    ids.Add(s);
                }

                if (row.Action != OperationItemAction.Skip && row.DestinationSourceId is { } d2)
                {
                    ids.Add(d2);
                }
            }

            after = page[^1].Seq;
        }

        return [.. ids.Order()];
    }

    /// <summary>The job's subject is a name, not a sentence: the UI shows it next to the localized kind ("JobKind_FileOperation").</summary>
    private static string SubjectOf(FileOperationRecord record) =>
        record.Destination is { } d ? Path.GetFileName(Path.TrimEndingDirectorySeparator(d)) is { Length: > 0 } name ? name : d
        : record.Kind.ToString();
}
