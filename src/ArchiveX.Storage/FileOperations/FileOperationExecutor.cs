using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Integrity;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.FileOperations;

/// <summary>Test seams (fault injection, crash points). Production uses none.</summary>
internal sealed class FileOperationHooks
{
    /// <summary>
    /// Called at each durable point of a row: <c>copying</c> (first chunk written to staging), <c>prepared</c>, <c>committed</c>,
    /// <c>source-removed</c>. A test throws here to simulate a crash, or blocks to be killed.
    /// </summary>
    public Action<Guid, int, string>? At { get; init; }
}

/// <summary>
/// Executes an approved plan row by row from its journal (ADR-145, ADR-146). Every row is re-checked against the facts the planner
/// recorded before anything changes; a row's problem ends that row only (others continue); the journal records each durable step,
/// so a restart resumes exactly where the disk is, and a roll-back undoes only what is provably ArchiveX's own work.
/// <para>Invariants (docs/FILE_OPERATIONS.md §3): a source is removed only after its copy at the destination was verified by
/// SHA-256 and the source was re-checked unchanged; nothing is ever overwritten; staging files never carry a final name; the
/// catalog changes in the same transaction as the row's final step.</para>
/// </summary>
public sealed class FileOperationExecutor
{
    private const int BufferSize = 1024 * 1024;
    private const int Page = 200;

    private readonly IFileOperationStore _store;
    private readonly IFileOperationFileSystem _fs;
    private readonly IContentHasher _hasher;
    private readonly FileOperationOptions _options;
    private readonly ILogger<FileOperationExecutor> _logger;

    /// <summary>CHECK2-006: the Mark-of-the-Web zone recorded at import, for vault copies (whose stored blob carries no zone stream).</summary>
    private readonly Application.Preview.IItemMetadataStore? _metadata;
    private readonly FileOperationHooks _hooks;

    public FileOperationExecutor(IFileOperationStore store, IFileOperationFileSystem fs, IContentHasher hasher, FileOperationOptions options, ILogger<FileOperationExecutor> logger,
        Application.Preview.IItemMetadataStore? metadata = null)
        : this(store, fs, hasher, options, logger, new FileOperationHooks(), metadata)
    {
    }

    internal FileOperationExecutor(IFileOperationStore store, IFileOperationFileSystem fs, IContentHasher hasher, FileOperationOptions options,
        ILogger<FileOperationExecutor> logger, FileOperationHooks hooks, Application.Preview.IItemMetadataStore? metadata = null)
    {
        _metadata = metadata;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
    }

    /// <summary>The staging name of a row: unique to the operation and row, hidden from scans (<c>*.tmp</c> is a default exclusion).</summary>
    public static string StagingNameOf(Guid operationId, int seq) =>
        string.Create(CultureInfo.InvariantCulture, $".axop-{operationId:N}-{seq}.tmp");

    /// <summary>Runs (or resumes, or rolls back) the operation. Returns the counts; the operation is Finished when no row is left.</summary>
    public async Task<OperationCounts> RunAsync(Guid operationId, Action<JobProgress>? progress, Func<JobProgress, Task>? checkpoint, CancellationToken cancellationToken)
    {
        var op = await _store.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false)
            ?? throw new JobFailedException("fileop.missing", "The file operation no longer exists.", transient: false);
        if (op.State == FileOperationState.Finished)
        {
            return op.Counts;
        }

        if (op.State != FileOperationState.Approved)
        {
            throw new JobFailedException("fileop.notapproved", "The file operation was not approved; nothing was changed.", transient: false);
        }

        var rollback = op.RollbackRequested;
        long done = op.Counts.Total - op.Counts.Unfinished;
        long bytesDone = 0;
        var after = -1;
        while (true)
        {
            var rows = await _store.GetItemsAsync(operationId, after, Page, unfinishedOnly: true, CancellationToken.None).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                break;
            }

            var i = 0;
            while (i < rows.Count)
            {
                cancellationToken.ThrowIfCancellationRequested(); // between rows (or groups) only: pause, cancel and shutdown stop here
                var group = GroupAt(rows, i, rollback);
                var first = group[0];
                var report = new JobProgress(done, op.ItemCount, bytesDone, op.BytesPlanned, first.DisplayName);
                progress?.Invoke(report);
                if (IsGroupable(first, rollback))
                {
                    // Group commit (ADR-145): one journal transaction for the group's prepared steps and one for its final steps,
                    // instead of two per file. Each row keeps its own steps, so recovery is per row exactly as without groups.
                    var groupDone = done;
                    void Started(OperationItemRecord r) => progress?.Invoke(new JobProgress(groupDone++, op.ItemCount, bytesDone, op.BytesPlanned, r.DisplayName));
                    await (first.Action switch
                    {
                        OperationItemAction.Copy => CopyGroupAsync(op, group, Started, cancellationToken),
                        OperationItemAction.Rename => RenameGroupAsync(op, group, Started),
                        _ => SkipGroupAsync(op, group),
                    }).ConfigureAwait(false);
                }
                else if (rollback)
                {
                    await CompensateAsync(op, first).ConfigureAwait(false);
                }
                else
                {
                    await ExecuteAsync(op, first, b => progress?.Invoke(report with { BytesDone = bytesDone + b }), cancellationToken).ConfigureAwait(false);
                }

                foreach (var row in group)
                {
                    if (row.Action is OperationItemAction.Copy or OperationItemAction.CopyThenRecycle)
                    {
                        bytesDone += row.SourceSize ?? 0;
                    }
                }

                done += group.Count;
                after = group[^1].Seq;
                i += group.Count;
                if (checkpoint is not null)
                {
                    await checkpoint(new JobProgress(done, op.ItemCount, bytesDone, op.BytesPlanned, group[^1].DisplayName)).ConfigureAwait(false);
                }
            }
        }

        var counts = await _store.CountAsync(operationId, CancellationToken.None).ConfigureAwait(false);
        if (counts.Unfinished == 0)
        {
            await _store.FinishOperationAsync(operationId, counts, rollback, CancellationToken.None).ConfigureAwait(false);
        }

        return counts;
    }

    // ================================================================== groups

    private const int MaxGroupRows = 64;
    private const long MaxGroupBytes = 64L * 1024 * 1024;

    private static bool IsGroupable(OperationItemRecord row, bool rollback) =>
        row.Action == OperationItemAction.Skip
        || (!rollback && row.Step == OperationItemStep.Pending && row.Action is OperationItemAction.Copy or OperationItemAction.Rename);

    /// <summary>Consecutive rows that can share journal transactions: planned skips, or fresh copies or renames (never mixed).</summary>
    private static List<OperationItemRecord> GroupAt(IReadOnlyList<OperationItemRecord> rows, int start, bool rollback)
    {
        var first = rows[start];
        var group = new List<OperationItemRecord> { first };
        if (!IsGroupable(first, rollback))
        {
            return group;
        }

        var bytes = first.SourceSize ?? 0;
        for (var j = start + 1; j < rows.Count && group.Count < MaxGroupRows; j++)
        {
            var next = rows[j];
            if (next.Action != first.Action || !IsGroupable(next, rollback))
            {
                break;
            }

            bytes += next.SourceSize ?? 0;
            if (first.Action == OperationItemAction.Copy && bytes > MaxGroupBytes)
            {
                break;
            }

            group.Add(next);
        }

        return group;
    }

    private async Task SkipGroupAsync(FileOperationRecord op, List<OperationItemRecord> group) =>
        await _store.FinishManyAsync(op.Id, group.Select(r => new RowFinish(r.Seq, r.Step, OperationItemOutcome.Skipped, r.Issue)).ToList(), CancellationToken.None)
            .ConfigureAwait(false);

    /// <summary>Copies: each file staged and verified; one transaction marks them prepared; each is committed; one transaction finishes them.</summary>
    private async Task CopyGroupAsync(FileOperationRecord op, List<OperationItemRecord> group, Action<OperationItemRecord> started, CancellationToken cancellationToken)
    {
        var prepared = new List<(OperationItemRecord Row, string Hash, string? Id)>();
        try
        {
            foreach (var row in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                started(row);
                try
                {
                    if (await PrepareCopyAsync(op, row, _ => { }, cancellationToken).ConfigureAwait(false) is { } staged)
                    {
                        prepared.Add((row, staged.Hash, staged.Id));
                    }
                }
                catch (Exception ex) when (IsItemError(ex))
                {
                    TryDeleteStaging(op, row);
                    _logger.LogWarning(ex, "File operation {Operation} row {Seq} failed", op.Id, row.Seq);
                    await FinishAsync(op, row, OperationItemStep.Pending, OperationItemOutcome.Failed, Classify(ex, row), ex.Message).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Not journaled yet: these verified staging copies are discarded, so a cancelled or paused job leaves nothing behind.
            foreach (var p in prepared)
            {
                TryDeleteStaging(op, p.Row);
            }

            throw;
        }

        await _store.AdvanceManyAsync(op.Id, prepared.Select(p => new StepChange(p.Row.Seq, OperationItemStep.Pending, OperationItemStep.Prepared, p.Hash, p.Id)).ToList(),
            CancellationToken.None).ConfigureAwait(false);
        foreach (var p in prepared)
        {
            _hooks.At?.Invoke(op.Id, p.Row.Seq, "prepared");
        }

        var finishes = new List<RowFinish>(prepared.Count);
        foreach (var (row, hash, id) in prepared)
        {
            var staging = StagingPathOf(op, row);
            try
            {
                if (_fs.Probe(row.DestinationPath!).Exists)
                {
                    _fs.DeleteOwnFile(staging, id);
                    finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared, OperationItemOutcome.Skipped, OperationIssue.DestinationExists));
                    continue;
                }

                _fs.MoveNoReplace(staging, row.DestinationPath!, id);
                finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared, OperationItemOutcome.Succeeded, OperationIssue.None, null,
                    AddCopy(op, row with { ContentHash = hash, DestinationFileId = id })));
            }
            catch (Exception ex) when (IsItemError(ex))
            {
                TryDeleteStaging(op, row);
                var issue = Classify(ex, row);
                finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared,
                    issue == OperationIssue.DestinationExists ? OperationItemOutcome.Skipped : OperationItemOutcome.Failed, issue, ex.Message));
            }
        }

        await _store.FinishManyAsync(op.Id, finishes, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Same-volume moves: intents (with file ids) in one transaction, the renames, then one transaction with the catalog changes.</summary>
    private async Task RenameGroupAsync(FileOperationRecord op, List<OperationItemRecord> group, Action<OperationItemRecord> started)
    {
        var intents = new List<OperationItemRecord>();
        var early = new List<RowFinish>();
        var vacating = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // Phase 20: names an earlier row of this group renames away
        foreach (var row in group)
        {
            started(row);
            try
            {
                if (RevalidateSource(row) is var problem and not OperationIssue.None)
                {
                    early.Add(new RowFinish(row.Seq, OperationItemStep.Pending, Skipped(problem), problem));
                }
                else if (RevalidateDestinationFolder(row.DestinationPath!) is var destProblem and not OperationIssue.None)
                {
                    early.Add(new RowFinish(row.Seq, OperationItemStep.Pending, OperationItemOutcome.Failed, destProblem));
                }
                else if (TargetTaken(row) && !vacating.Contains(Path.GetFullPath(row.DestinationPath!)))
                {
                    early.Add(new RowFinish(row.Seq, OperationItemStep.Pending, OperationItemOutcome.Skipped, OperationIssue.DestinationExists));
                }
                else
                {
                    // A target an earlier row of the group vacates is still occupied now; the rename itself never replaces, so if that
                    // earlier row does not run, this one fails safely as "destination exists".
                    intents.Add(row with { DestinationFileId = _fs.Probe(row.SourcePath!).FileId });
                    vacating.Add(Path.GetFullPath(row.SourcePath!));
                }
            }
            catch (Exception ex) when (IsItemError(ex))
            {
                early.Add(new RowFinish(row.Seq, OperationItemStep.Pending, OperationItemOutcome.Failed, Classify(ex, row), ex.Message));
            }
        }

        await _store.FinishManyAsync(op.Id, early, CancellationToken.None).ConfigureAwait(false);
        await _store.AdvanceManyAsync(op.Id, intents.Select(r => new StepChange(r.Seq, OperationItemStep.Pending, OperationItemStep.Prepared, null, r.DestinationFileId)).ToList(),
            CancellationToken.None).ConfigureAwait(false);
        foreach (var row in intents)
        {
            _hooks.At?.Invoke(op.Id, row.Seq, "prepared");
        }

        var finishes = new List<RowFinish>(intents.Count);
        foreach (var row in intents)
        {
            try
            {
                _fs.MoveNoReplace(row.SourcePath!, row.DestinationPath!, row.DestinationFileId);
                _hooks.At?.Invoke(op.Id, row.Seq, "source-removed");
                finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared, OperationItemOutcome.Succeeded, OperationIssue.None, null, MovedCatalog(op, row)));
            }
            catch (Exception ex) when (IsItemError(ex))
            {
                var issue = Classify(ex, row);
                finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared,
                    issue is OperationIssue.DestinationExists or OperationIssue.SourceChanged ? OperationItemOutcome.Skipped : OperationItemOutcome.Failed, issue, ex.Message));
            }
        }

        await _store.FinishManyAsync(op.Id, finishes, CancellationToken.None).ConfigureAwait(false);
    }

    // ================================================================== forward execution

    private async Task ExecuteAsync(FileOperationRecord op, OperationItemRecord row, Action<long> bytes, CancellationToken cancellationToken)
    {
        var step = row.Step;
        try
        {
            switch (row.Action)
            {
                case OperationItemAction.Skip:
                    await FinishAsync(op, row, step, OperationItemOutcome.Skipped, row.Issue).ConfigureAwait(false);
                    return;
                case OperationItemAction.Copy:
                case OperationItemAction.CopyThenRecycle:
                    await TransferAsync(op, row, bytes, cancellationToken).ConfigureAwait(false);
                    return;
                case OperationItemAction.Rename:
                    await RenameAsync(op, row).ConfigureAwait(false);
                    return;
                case OperationItemAction.Recycle:
                    await RecycleAsync(op, row, cancellationToken).ConfigureAwait(false);
                    return;
                default:
                    throw new InvalidOperationException($"Unknown action {row.Action}.");
            }
        }
        catch (Exception ex) when (IsItemError(ex))
        {
            // One file's problem: report it on this row and go on. Anything left behind for this row is ArchiveX's staging file,
            // removed here; the source and any committed destination are untouched by this path.
            var current = await CurrentStepAsync(op, row).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            if (current == OperationItemStep.Pending || (current == OperationItemStep.Prepared && row.Action is OperationItemAction.Copy or OperationItemAction.CopyThenRecycle))
            {
                TryDeleteStaging(op, row);
            }

            var issue = Classify(ex, row);
            _logger.LogWarning(ex, "File operation {Operation} row {Seq} failed: {Issue}", op.Id, row.Seq, issue);
            if (current == OperationItemStep.Committed)
            {
                // The verified copy exists and the source was not removed: report the copy, keep both.
                await FinishAsync(op, row, current.Value, OperationItemOutcome.SourceKept, issue, ex.Message, AddCopy(op, row)).ConfigureAwait(false);
                return;
            }

            if (current == OperationItemStep.SourceRemoved)
            {
                // The source is gone and the destination verified: only the catalog was left. Retry it rather than fail the row.
                await FinishMovedAsync(op, row, current.Value).ConfigureAwait(false);
                return;
            }

            await FinishAsync(op, row, current.Value, OperationItemOutcome.Failed, issue, ex.Message).ConfigureAwait(false);
        }
    }

    /// <summary>Copy, and cross-volume move (copy → verify → commit → Recycle Bin → catalog).</summary>
    private async Task TransferAsync(FileOperationRecord op, OperationItemRecord row, Action<long> bytes, CancellationToken cancellationToken)
    {
        var dest = row.DestinationPath!;
        var staging = StagingPathOf(op, row);
        var step = row.Step;
        var hash = row.ContentHash;
        var stagingId = row.DestinationFileId;
        var resumed = step != OperationItemStep.Pending;

        if (step == OperationItemStep.Pending)
        {
            if (await PrepareCopyAsync(op, row, bytes, cancellationToken).ConfigureAwait(false) is not { } staged)
            {
                return; // the row was finished here (skipped or failed; nothing left behind)
            }

            hash = staged.Hash;
            stagingId = staged.Id;
            // Durable before the one effect it announces: after a crash the journal knows the staging file's hash and identity, so
            // a committed destination is recognized as ArchiveX's own by its file id, never by its name.
            await AdvanceAsync(op, row, OperationItemStep.Pending, OperationItemStep.Prepared, hash, stagingId).ConfigureAwait(false);
            _hooks.At?.Invoke(op.Id, row.Seq, "prepared");
            step = OperationItemStep.Prepared;
        }

        if (step == OperationItemStep.Prepared)
        {
            var stagingFacts = _fs.Probe(staging);
            var destFacts = _fs.Probe(dest);
            if (stagingFacts.IsRegularFile && stagingFacts.FileId == stagingId)
            {
                if (resumed && (await _hasher.ComputeFileAsync(staging, null, CancellationToken.None).ConfigureAwait(false)).Value != hash)
                {
                    // A staging file that no longer verifies after a restart is discarded and the row starts again.
                    _fs.DeleteOwnFile(staging, stagingId);
                    await AdvanceAsync(op, row, OperationItemStep.Prepared, OperationItemStep.Pending).ConfigureAwait(false);
                    await TransferAsync(op, row with { Step = OperationItemStep.Pending, ContentHash = null, DestinationFileId = null }, bytes, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (destFacts.Exists)
                {
                    _fs.DeleteOwnFile(staging, stagingId);
                    await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.DestinationExists).ConfigureAwait(false);
                    return;
                }

                // Commit: the verified staging file takes its final name (same folder, so one rename). Never an overwrite.
                _fs.MoveNoReplace(staging, dest, stagingId);
                destFacts = _fs.Probe(dest);
            }
            else if (!await CommittedCopyIsOursAsync(dest, destFacts, stagingId, hash, row.SourceSize).ConfigureAwait(false))
            {
                if (destFacts.Exists)
                {
                    // Our staging file is gone and someone else's file has the final name: nothing of ours remains to commit.
                    await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationChanged,
                        "The verified copy disappeared before it was committed and another file now has the destination name.").ConfigureAwait(false);
                    return;
                }

                // The staging file vanished (removed by another program): start the row again from the source.
                await AdvanceAsync(op, row, OperationItemStep.Prepared, OperationItemStep.Pending).ConfigureAwait(false);
                await TransferAsync(op, row with { Step = OperationItemStep.Pending, ContentHash = null, DestinationFileId = null }, bytes, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (row.Action == OperationItemAction.Copy)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Succeeded, OperationIssue.None, null,
                    AddCopy(op, row with { ContentHash = hash, DestinationFileId = stagingId })).ConfigureAwait(false);
                return;
            }

            await AdvanceAsync(op, row, OperationItemStep.Prepared, OperationItemStep.Committed, null, destFacts.FileId).ConfigureAwait(false);
            _hooks.At?.Invoke(op.Id, row.Seq, "committed");
            step = OperationItemStep.Committed;
            resumed = false;
        }

        row = row with { ContentHash = hash, DestinationFileId = stagingId };
        if (step == OperationItemStep.Committed)
        {
            if (!await DestinationIsOursAsync(row, rehash: resumed).ConfigureAwait(false))
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationChanged,
                    "The copy at the destination changed after it was verified. The original was not removed.").ConfigureAwait(false);
                return;
            }

            var source = _fs.Probe(row.SourcePath!);
            if (!source.Exists)
            {
                if (!RootReachable(row.SourcePath!))
                {
                    await FinishAsync(op, row, step, OperationItemOutcome.SourceKept, OperationIssue.SourceOffline,
                        "The original's drive is not connected, so it was not removed. The verified copy is at the destination.", AddCopy(op, row)).ConfigureAwait(false);
                    return;
                }

                // Gone while its verified copy exists: it went to the Recycle Bin just before an interruption (or another program removed it).
                await AdvanceAsync(op, row, OperationItemStep.Committed, OperationItemStep.SourceRemoved).ConfigureAwait(false);
            }
            else
            {
                if (SourceChanged(row, source))
                {
                    // The copy holds the content as it was; the newer original stays. Not catalogued: the next scan indexes the copy.
                    await FinishAsync(op, row, step, OperationItemOutcome.SourceKept, OperationIssue.SourceChanged,
                        "The original changed after it was copied, so it was kept. The copy at the destination has the earlier content.").ConfigureAwait(false);
                    return;
                }

                var result = _fs.CanRecycle(row.SourcePath!) ? _fs.Recycle(row.SourcePath!) : RecycleResult.Unavailable;
                if (result != RecycleResult.Recycled)
                {
                    var issue = result == RecycleResult.Declined ? OperationIssue.RecycleDeclined : OperationIssue.NoRecycleBin;
                    await FinishAsync(op, row, step, OperationItemOutcome.SourceKept, issue, null, AddCopy(op, row)).ConfigureAwait(false);
                    return;
                }

                if (_fs.Probe(row.SourcePath!).Exists)
                {
                    await FinishAsync(op, row, step, OperationItemOutcome.SourceKept, OperationIssue.IoError,
                        "Windows reported the original as recycled, but it is still there.", AddCopy(op, row)).ConfigureAwait(false);
                    return;
                }

                await AdvanceAsync(op, row, OperationItemStep.Committed, OperationItemStep.SourceRemoved).ConfigureAwait(false);
                _hooks.At?.Invoke(op.Id, row.Seq, "source-removed");
            }

            step = OperationItemStep.SourceRemoved;
        }

        if (step == OperationItemStep.SourceRemoved)
        {
            await FinishMovedAsync(op, row, step).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The Pending step of a copy: re-checks the source, the destination folder, the name and the free space, then stages and verifies
    /// the copy. Returns the staging file's hash and id, or null when the row was finished here (skipped or failed, nothing left behind).
    /// </summary>
    private async Task<(string Hash, string? Id)?> PrepareCopyAsync(FileOperationRecord op, OperationItemRecord row, Action<long> bytes, CancellationToken cancellationToken)
    {
        var dest = row.DestinationPath!;
        var staging = StagingPathOf(op, row);
        var step = OperationItemStep.Pending;
        _fs.DeleteOwnFile(staging, null); // left by an interrupted attempt of this very row (the name is unique to it)
        if (RevalidateSource(row) is var problem and not OperationIssue.None)
        {
            await FinishAsync(op, row, step, Skipped(problem), problem).ConfigureAwait(false);
            return null;
        }

        if (RevalidateDestinationFolder(dest) is var destProblem and not OperationIssue.None)
        {
            await FinishAsync(op, row, step, OperationItemOutcome.Failed, destProblem).ConfigureAwait(false);
            return null;
        }

        if (_fs.Probe(dest).Exists)
        {
            await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.DestinationExists).ConfigureAwait(false);
            return null;
        }

        if (_fs.GetVolume(Path.GetDirectoryName(dest)!) is { FreeBytes: long free } && free < (row.SourceSize ?? 0) + _options.FreeSpaceMargin)
        {
            await FinishAsync(op, row, step, OperationItemOutcome.Failed, OperationIssue.InsufficientSpace).ConfigureAwait(false);
            return null;
        }

        var copied = await CopyToStagingAsync(op, row, staging, bytes, cancellationToken).ConfigureAwait(false);
        if (copied is null)
        {
            return null; // the row was finished (source changed, verification failed)
        }

        return (copied, _fs.Probe(staging).FileId);
    }

    /// <summary>Same-volume move: record the intent (with the file id), rename through the file's handle, then the catalog.</summary>
    private async Task RenameAsync(FileOperationRecord op, OperationItemRecord row)
    {
        var dest = row.DestinationPath!;
        var step = row.Step;
        if (step == OperationItemStep.Pending)
        {
            if (RevalidateSource(row) is var problem and not OperationIssue.None)
            {
                await FinishAsync(op, row, step, Skipped(problem), problem).ConfigureAwait(false);
                return;
            }

            if (RevalidateDestinationFolder(dest) is var destProblem and not OperationIssue.None)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Failed, destProblem).ConfigureAwait(false);
                return;
            }

            if (TargetTaken(row))
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.DestinationExists).ConfigureAwait(false);
                return;
            }

            var id = _fs.Probe(row.SourcePath!).FileId;
            await AdvanceAsync(op, row, OperationItemStep.Pending, OperationItemStep.Prepared, null, id).ConfigureAwait(false);
            row = row with { DestinationFileId = id };
            _hooks.At?.Invoke(op.Id, row.Seq, "prepared");
            step = OperationItemStep.Prepared;
        }

        if (step == OperationItemStep.Prepared)
        {
            var id = row.DestinationFileId;
            var source = _fs.Probe(row.SourcePath!);
            var target = _fs.Probe(dest);
            if (IsSameFile(row, source, id))
            {
                // A case-only rename (a.jpg → A.jpg) finds the file itself at the target: NTFS compares names without case.
                if (target.Exists && !IsCaseOnly(row))
                {
                    await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.DestinationExists).ConfigureAwait(false);
                    return;
                }

                if (SourceChanged(row, source))
                {
                    await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.SourceChanged).ConfigureAwait(false);
                    return;
                }

                _fs.MoveNoReplace(row.SourcePath!, dest, id);
            }
            else if (!IsSameFile(row, target, id))
            {
                // Neither the old nor the new path holds the file that was checked: another program moved or replaced it.
                await FinishAsync(op, row, step, source.Exists || target.Exists ? OperationItemOutcome.Blocked : OperationItemOutcome.Skipped,
                    source.Exists || target.Exists ? OperationIssue.SourceChanged : RootReachable(row.SourcePath!) ? OperationIssue.SourceMissing : OperationIssue.SourceOffline)
                    .ConfigureAwait(false);
                return;
            }

            await AdvanceAsync(op, row, OperationItemStep.Prepared, OperationItemStep.SourceRemoved).ConfigureAwait(false);
            _hooks.At?.Invoke(op.Id, row.Seq, "source-removed");
            step = OperationItemStep.SourceRemoved;
        }

        if (step == OperationItemStep.SourceRemoved)
        {
            await FinishMovedAsync(op, row, step).ConfigureAwait(false);
        }
    }

    /// <summary>Duplicate clean-up: both copies re-hashed, then this one goes to the Recycle Bin, then the catalog.</summary>
    private async Task RecycleAsync(FileOperationRecord op, OperationItemRecord row, CancellationToken cancellationToken)
    {
        var step = row.Step;
        if (step == OperationItemStep.Pending)
        {
            if (RevalidateSource(row) is var problem and not OperationIssue.None)
            {
                await FinishAsync(op, row, step, Skipped(problem), problem).ConfigureAwait(false);
                return;
            }

            var check = await VerifyDuplicateAsync(row, cancellationToken).ConfigureAwait(false);
            if (check != OperationIssue.None)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Skipped, check).ConfigureAwait(false);
                return;
            }

            await AdvanceAsync(op, row, OperationItemStep.Pending, OperationItemStep.Prepared, row.ExpectedHash).ConfigureAwait(false);
            _hooks.At?.Invoke(op.Id, row.Seq, "prepared");
            step = OperationItemStep.Prepared;
        }
        else if (step == OperationItemStep.Prepared && _fs.Probe(row.SourcePath!).Exists)
        {
            // Resumed: the earlier verification may be stale; repeat it before removing anything.
            var check = await VerifyDuplicateAsync(row, cancellationToken).ConfigureAwait(false);
            if (check != OperationIssue.None)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Skipped, check).ConfigureAwait(false);
                return;
            }
        }

        if (step == OperationItemStep.Prepared)
        {
            var source = _fs.Probe(row.SourcePath!);
            if (source.Exists)
            {
                var result = _fs.CanRecycle(row.SourcePath!) ? _fs.Recycle(row.SourcePath!) : RecycleResult.Unavailable;
                if (result != RecycleResult.Recycled)
                {
                    await FinishAsync(op, row, step, OperationItemOutcome.Skipped,
                        result == RecycleResult.Declined ? OperationIssue.RecycleDeclined : OperationIssue.NoRecycleBin).ConfigureAwait(false);
                    return;
                }

                if (_fs.Probe(row.SourcePath!).Exists)
                {
                    await FinishAsync(op, row, step, OperationItemOutcome.Failed, OperationIssue.IoError, "Windows reported the file as recycled, but it is still there.").ConfigureAwait(false);
                    return;
                }
            }
            else if (!RootReachable(row.SourcePath!))
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Failed, OperationIssue.SourceOffline).ConfigureAwait(false);
                return;
            }

            await AdvanceAsync(op, row, OperationItemStep.Prepared, OperationItemStep.SourceRemoved).ConfigureAwait(false);
            _hooks.At?.Invoke(op.Id, row.Seq, "source-removed");
            step = OperationItemStep.SourceRemoved;
        }

        if (step == OperationItemStep.SourceRemoved)
        {
            await FinishAsync(op, row, step, OperationItemOutcome.Succeeded, OperationIssue.None, null,
                row.LocationId is { } loc ? new RecycledLocation(loc) : null).ConfigureAwait(false);
        }
    }

    // ================================================================== roll-back (compensation)

    /// <summary>
    /// Undoes what is provably ArchiveX's own work and finishes forward what cannot be undone without the Recycle Bin (ADR-146).
    /// Never deletes a file whose identity (file id) and content (SHA-256) are not the ones ArchiveX recorded; never touches the only copy.
    /// </summary>
    private async Task CompensateAsync(FileOperationRecord op, OperationItemRecord row)
    {
        var step = row.Step;
        try
        {
            if (row.Action == OperationItemAction.Skip)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Skipped, row.Issue).ConfigureAwait(false);
                return;
            }

            if (step == OperationItemStep.Pending)
            {
                if (row.Action is OperationItemAction.Copy or OperationItemAction.CopyThenRecycle)
                {
                    _fs.DeleteOwnFile(StagingPathOf(op, row), null);
                }

                await FinishAsync(op, row, step, OperationItemOutcome.NotStarted, OperationIssue.None).ConfigureAwait(false);
                return;
            }

            switch (row.Action)
            {
                case OperationItemAction.Copy:
                case OperationItemAction.CopyThenRecycle:
                    await CompensateTransferAsync(op, row).ConfigureAwait(false);
                    return;
                case OperationItemAction.Rename:
                    await CompensateRenameAsync(op, row).ConfigureAwait(false);
                    return;
                case OperationItemAction.Recycle:
                    if (step == OperationItemStep.Prepared && _fs.Probe(row.SourcePath!).Exists)
                    {
                        await FinishAsync(op, row, step, OperationItemOutcome.NotStarted, OperationIssue.None).ConfigureAwait(false);
                    }
                    else
                    {
                        // In the Recycle Bin already: restoring it is the user's choice there; the catalog records what happened.
                        if (step == OperationItemStep.Prepared)
                        {
                            await AdvanceAsync(op, row, step, OperationItemStep.SourceRemoved).ConfigureAwait(false);
                            step = OperationItemStep.SourceRemoved;
                        }

                        await FinishAsync(op, row, step, OperationItemOutcome.Succeeded, OperationIssue.None,
                            "Already in the Recycle Bin when the roll-back ran; restore it from there if needed.",
                            row.LocationId is { } loc ? new RecycledLocation(loc) : null).ConfigureAwait(false);
                    }

                    return;
            }
        }
        catch (Exception ex) when (IsItemError(ex))
        {
            _logger.LogWarning(ex, "Roll-back of file operation {Operation} row {Seq} could not complete", op.Id, row.Seq);
            if (await CurrentStepAsync(op, row).ConfigureAwait(false) is { } current)
            {
                await FinishAsync(op, row, current, OperationItemOutcome.Blocked, Classify(ex, row), ex.Message).ConfigureAwait(false);
            }
        }
    }

    private async Task CompensateTransferAsync(FileOperationRecord op, OperationItemRecord row)
    {
        var step = row.Step;
        var staging = StagingPathOf(op, row);
        var dest = row.DestinationPath!;
        _fs.DeleteOwnFile(staging, row.DestinationFileId); // an uncommitted staging copy is always ArchiveX's alone

        if (step == OperationItemStep.SourceRemoved)
        {
            await FinishMovedAsync(op, row, step, "The original was already in the Recycle Bin, so the move was completed instead of rolled back.").ConfigureAwait(false);
            return;
        }

        var destFacts = _fs.Probe(dest);
        var ours = destFacts.IsRegularFile && row.DestinationFileId is not null && destFacts.FileId == row.DestinationFileId;
        if (!ours)
        {
            if (step == OperationItemStep.Committed && destFacts.Exists)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationChanged,
                    "The copy at the destination was replaced by another file; nothing was deleted.").ConfigureAwait(false);
                return;
            }

            // Nothing of ours was committed (or it is gone): nothing to undo.
            await FinishAsync(op, row, step, OperationItemOutcome.RolledBack, OperationIssue.None).ConfigureAwait(false);
            return;
        }

        if (row.Action == OperationItemAction.CopyThenRecycle && !_fs.Probe(row.SourcePath!).Exists)
        {
            // The destination is now the only copy: it is kept and recorded (never neither).
            if (step == OperationItemStep.Prepared)
            {
                await AdvanceAsync(op, row, step, OperationItemStep.Committed, null, destFacts.FileId).ConfigureAwait(false);
                step = OperationItemStep.Committed;
            }

            if (await DestinationIsOursAsync(row, rehash: true).ConfigureAwait(false))
            {
                await AdvanceAsync(op, row, step, OperationItemStep.SourceRemoved).ConfigureAwait(false);
                await FinishMovedAsync(op, row, OperationItemStep.SourceRemoved, "The original was no longer at its old place, so the copy was kept and recorded.").ConfigureAwait(false);
            }
            else
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationChanged).ConfigureAwait(false);
            }

            return;
        }

        if (!await DestinationIsOursAsync(row, rehash: true).ConfigureAwait(false))
        {
            await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationChanged,
                "The copy at the destination changed after ArchiveX wrote it; it was not deleted.").ConfigureAwait(false);
            return;
        }

        // Check #2 (CHECK2-032): the copy is deleted only when the original is provably still in place and unchanged. If the original
        // is gone, its drive is not reachable, or it no longer matches what was recorded, the verified copy may be the only one left (or
        // the only one holding that content): it is kept and recorded as a completed copy instead.
        var original = _fs.Probe(row.SourcePath!);
        if (!original.IsRegularFile || SourceChanged(row, original))
        {
            var why = !original.Exists
                ? RootReachable(row.SourcePath!)
                    ? "The original was no longer at its old place, so the verified copy was kept instead of rolled back."
                    : "The original's drive is not connected, so the verified copy was kept instead of rolled back."
                : "The original changed after it was copied, so the verified copy was kept instead of rolled back.";

            // A move whose original is still there (changed) ends with both files: reported as "copied, original kept", not as moved.
            var outcome = row.Action == OperationItemAction.CopyThenRecycle && original.Exists ? OperationItemOutcome.SourceKept : OperationItemOutcome.Succeeded;
            await FinishAsync(op, row, step, outcome, outcome == OperationItemOutcome.SourceKept ? OperationIssue.SourceChanged : OperationIssue.None, why,
                AddCopy(op, row)).ConfigureAwait(false);
            return;
        }

        // ArchiveX's own verified copy, with the original still in place and unchanged: removing it restores the state before the operation.
        _fs.DeleteOwnFile(dest, row.DestinationFileId);
        await FinishAsync(op, row, step, OperationItemOutcome.RolledBack, OperationIssue.None).ConfigureAwait(false);
    }

    private async Task CompensateRenameAsync(FileOperationRecord op, OperationItemRecord row)
    {
        var step = row.Step;
        var id = row.DestinationFileId;
        var source = _fs.Probe(row.SourcePath!);
        var target = _fs.Probe(row.DestinationPath!);
        if (IsCaseOnly(row))
        {
            // Both names reach the same file, so the journal cannot tell from a probe whether the case changed: putting the old name back
            // through the file's handle (identity-checked) is right either way, and a no-op when the rename never happened.
            if (IsSameFile(row, source, id))
            {
                _fs.MoveNoReplace(row.DestinationPath!, row.SourcePath!, id);
                await FinishAsync(op, row, step, OperationItemOutcome.RolledBack, OperationIssue.None).ConfigureAwait(false);
            }
            else
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.SourceChanged,
                    "The file under this name is not the one that was renamed; nothing was changed.").ConfigureAwait(false);
            }

            return;
        }

        if (IsSameFile(row, source, id))
        {
            await FinishAsync(op, row, step, OperationItemOutcome.NotStarted, OperationIssue.None).ConfigureAwait(false);
            return;
        }

        if (IsSameFile(row, target, id) && !source.Exists)
        {
            _fs.MoveNoReplace(row.DestinationPath!, row.SourcePath!, id);
            await FinishAsync(op, row, step, OperationItemOutcome.RolledBack, OperationIssue.None).ConfigureAwait(false);
            return;
        }

        await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.SourceChanged,
            "Neither path holds the file that was moved; nothing was changed.").ConfigureAwait(false);
    }

    // ================================================================== copy, verification, checks

    /// <summary>Streams the source to staging while hashing it, flushes, re-reads staging independently and compares (SHA-256).</summary>
    private async Task<string?> CopyToStagingAsync(FileOperationRecord op, OperationItemRecord row, string staging, Action<long> bytes, CancellationToken cancellationToken)
    {
        var size = row.SourceSize ?? 0;
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        string hash;
        DateTime sourceWrite;
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var source = _fs.OpenSource(row.SourcePath!);
            await using (source.ConfigureAwait(false))
            {
                // Exact write time while the file is open read-only (no other program can write it now).
                sourceWrite = File.GetLastWriteTimeUtc(row.SourcePath!);
                var target = _fs.CreateStaging(staging, size);
                await using (target.ConfigureAwait(false))
                {
                    long copied = 0, reported = 0;
                    var first = true;
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        sha.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        copied += read;
                        if (first)
                        {
                            first = false;
                            _hooks.At?.Invoke(op.Id, row.Seq, "copying");
                        }

                        if (copied - reported >= 8 * BufferSize)
                        {
                            reported = copied;
                            bytes(copied);
                        }
                    }

                    if (copied != size)
                    {
                        throw new SourceChangedException();
                    }

                    await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (target is FileStream file)
                    {
                        file.Flush(flushToDisk: true);
                    }
                }
            }

            hash = ContentHash.FromBytes(sha.GetHashAndReset()).Value;
        }
        catch (SourceChangedException)
        {
            TryDeleteStaging(op, row);
            await FinishAsync(op, row, OperationItemStep.Pending, OperationItemOutcome.Skipped, OperationIssue.SourceChanged).ConfigureAwait(false);
            return null;
        }
        catch
        {
            TryDeleteStaging(op, row); // cancelled or failed: an unverified copy never stays
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (SourceChanged(row, _fs.Probe(row.SourcePath!)))
        {
            TryDeleteStaging(op, row);
            await FinishAsync(op, row, OperationItemStep.Pending, OperationItemOutcome.Skipped, OperationIssue.SourceChanged).ConfigureAwait(false);
            return null;
        }

        string verify;
        try
        {
            verify = (await _hasher.ComputeFileAsync(staging, null, cancellationToken).ConfigureAwait(false)).Value;
        }
        catch
        {
            TryDeleteStaging(op, row);
            throw;
        }

        if (!string.Equals(verify, hash, StringComparison.Ordinal) || (row.ExpectedHash is { } expected && !string.Equals(expected, hash, StringComparison.Ordinal)))
        {
            TryDeleteStaging(op, row);
            await FinishAsync(op, row, OperationItemStep.Pending, OperationItemOutcome.Failed,
                row.ExpectedHash is not null && verify == hash ? OperationIssue.ContentChanged : OperationIssue.VerificationFailed,
                row.ExpectedHash is not null && verify == hash ? "The vault copy does not match its recorded SHA-256; run vault verification." : "The copy did not match the original when read back.")
                .ConfigureAwait(false);
            return null;
        }

        // Metadata policy (ADR-145): the write time and the Mark-of-the-Web zone travel with the content; nothing else does.
        // The zone stream is written first: writing an alternate data stream updates the file's write time (CHECK2-005), so the
        // write time is set last. (No exact read-back check: FAT32 stores write times in 2-second steps.)
        var zone = ZoneIdentifier.Read(row.SourcePath!);
        if (zone is null && _metadata is not null && row.ItemId is { } item)
        {
            // CHECK2-006: a vault blob has no zone stream (the zone is recorded as item metadata at import); a copy taken out of the vault
            // carries the recorded zone again, so Windows still warns before it runs or opens with elevated trust.
            zone = await _metadata.GetOriginZoneAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (zone is >= ZoneIdentifier.Internet)
        {
            ZoneIdentifier.Write(staging, zone.Value);
        }

        File.SetLastWriteTimeUtc(staging, sourceWrite);
        return hash;
    }

    private async Task<OperationIssue> VerifyDuplicateAsync(OperationItemRecord row, CancellationToken cancellationToken)
    {
        var keep = _fs.Probe(row.KeepPath!);
        if (!keep.IsRegularFile)
        {
            return OperationIssue.NoAvailableCopy;
        }

        var sourceHash = (await _hasher.ComputeFileAsync(row.SourcePath!, null, cancellationToken).ConfigureAwait(false)).Value;
        if (!string.Equals(sourceHash, row.ExpectedHash, StringComparison.Ordinal))
        {
            return OperationIssue.ContentChanged;
        }

        var keepHash = (await _hasher.ComputeFileAsync(row.KeepPath!, null, cancellationToken).ConfigureAwait(false)).Value;
        if (!string.Equals(keepHash, row.ExpectedHash, StringComparison.Ordinal))
        {
            return OperationIssue.NoAvailableCopy;
        }

        return SourceChanged(row, _fs.Probe(row.SourcePath!)) ? OperationIssue.SourceChanged : OperationIssue.None;
    }

    private async Task<bool> DestinationIsOursAsync(OperationItemRecord row, bool rehash)
    {
        var facts = _fs.Probe(row.DestinationPath!);
        if (!facts.IsRegularFile || facts.Size != (row.SourceSize ?? -1))
        {
            return false;
        }

        // Check #2 round 2 (CHECK2-025 follow-up): on a volume without stable file ids (FAT, exFAT) the copy is recognized by its
        // verified content instead, always re-hashed. Used only on the forward path; roll-back never deletes a copy without an id.
        if (row.DestinationFileId is null)
        {
            return facts.FileId is null && row.ContentHash is { } expected && await HashEqualsAsync(row.DestinationPath!, expected).ConfigureAwait(false);
        }

        if (facts.FileId != row.DestinationFileId)
        {
            return false;
        }

        return !rehash || await HashEqualsAsync(row.DestinationPath!, row.ContentHash).ConfigureAwait(false);
    }

    /// <summary>Resumed at Prepared, the staging file gone: is the file now at the destination the copy this row committed?</summary>
    private async Task<bool> CommittedCopyIsOursAsync(string dest, FileFacts destFacts, string? stagingId, string? hash, long? size)
    {
        if (!destFacts.IsRegularFile)
        {
            return false;
        }

        // With a file id the id decides. Without one (FAT, exFAT) "both null" proves nothing: the size and the verified SHA-256 must match.
        return stagingId is not null
            ? destFacts.FileId == stagingId
            : destFacts.FileId is null && destFacts.Size == (size ?? -1) && hash is not null && await HashEqualsAsync(dest, hash).ConfigureAwait(false);
    }

    private async Task<bool> HashEqualsAsync(string path, string? expected) =>
        expected is not null && string.Equals((await _hasher.ComputeFileAsync(path, null, CancellationToken.None).ConfigureAwait(false)).Value, expected, StringComparison.Ordinal);

    private OperationIssue RevalidateSource(OperationItemRecord row)
    {
        var facts = _fs.Probe(row.SourcePath!);
        if (!facts.Exists)
        {
            // A disconnected drive is never read as a deleted file.
            return RootReachable(row.SourcePath!) ? OperationIssue.SourceMissing : OperationIssue.SourceOffline;
        }

        if (facts.IsLink || facts.IsDirectory)
        {
            return OperationIssue.SourceIsLink;
        }

        if (facts.IsReparsePoint)
        {
            return OperationIssue.SourceOffline;
        }

        return SourceChanged(row, facts) ? OperationIssue.SourceChanged : OperationIssue.None;
    }

    private OperationIssue RevalidateDestinationFolder(string destinationPath)
    {
        var folder = Path.GetDirectoryName(destinationPath)!;
        var facts = _fs.Probe(folder);
        if (!facts.Exists || !facts.IsDirectory)
        {
            return OperationIssue.DestinationUnavailable;
        }

        // A destination folder swapped for a link after the preview is refused, not followed (ADR-147).
        return facts.IsReparsePoint && Path.GetPathRoot(folder) != folder ? OperationIssue.DestinationChanged : OperationIssue.None;
    }

    /// <summary>
    /// The file a rename row is about: by file id where the file system has one, otherwise by the size and write time the plan
    /// recorded (a rename changes neither).
    /// </summary>
    /// <summary>Phase 20: a rename that changes only the letter case of the name (the old and new path are one path to NTFS).</summary>
    private static bool IsCaseOnly(OperationItemRecord row) =>
        row.SourcePath is { } s && row.DestinationPath is { } d && !string.Equals(s, d, StringComparison.Ordinal)
        && string.Equals(Path.GetFullPath(s), Path.GetFullPath(d), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when something other than the row's own file has the target name (a case-only rename finds its own file there).</summary>
    private bool TargetTaken(OperationItemRecord row)
    {
        var target = _fs.Probe(row.DestinationPath!);
        if (!target.Exists)
        {
            return false;
        }

        return !IsCaseOnly(row) || target.FileId is null || !string.Equals(target.FileId, _fs.Probe(row.SourcePath!).FileId, StringComparison.Ordinal);
    }

    private static bool IsSameFile(OperationItemRecord row, FileFacts facts, string? id) =>
        facts.IsRegularFile && (id is not null ? string.Equals(facts.FileId, id, StringComparison.Ordinal) : !SourceChanged(row, facts));

    private static bool SourceChanged(OperationItemRecord row, FileFacts facts) =>
        facts.Size != row.SourceSize || facts.LastWriteUtc != row.SourceWriteUtc
        || (row.SourceFileId is not null && facts.FileId is not null && !string.Equals(facts.FileId, row.SourceFileId, StringComparison.Ordinal));

    private bool RootReachable(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is not null && _fs.Probe(root).Exists;
    }

    private static OperationItemOutcome Skipped(OperationIssue issue) => issue == OperationIssue.SourceOffline ? OperationItemOutcome.Failed : OperationItemOutcome.Skipped;

    // ================================================================== journal helpers

    private static AddLocation? AddCopy(FileOperationRecord op, OperationItemRecord row) =>
        op.DestinationSourceId is { } ds && row.ItemId is { } item && row.ContentHash is { } hash
            ? new AddLocation(item, row.DestinationPath!, ds, new NewFileFacts(row.SourceSize ?? 0, row.SourceWriteUtc ?? default, hash, row.DestinationFileId, null))
            : null;

    private async Task FinishMovedAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep from, string? detail = null) =>
        await FinishAsync(op, row, from, OperationItemOutcome.Succeeded, OperationIssue.None, detail, MovedCatalog(op, row)).ConfigureAwait(false);

    /// <summary>The catalog change of a completed move: the location keeps its id and gets the facts of the file now at the destination.</summary>
    private MoveLocation? MovedCatalog(FileOperationRecord op, OperationItemRecord row)
    {
        // Phase 20: renames and undos land in a registered folder per row; Phase 19 plans have one for the whole operation.
        if (row.LocationId is not { } loc || (row.DestinationSourceId ?? op.DestinationSourceId) is not { } ds)
        {
            return null;
        }

        var dest = _fs.Probe(row.DestinationPath!);
        return new MoveLocation(loc, row.SourcePath!, row.DestinationPath!, ds,
            new NewFileFacts(dest.Exists ? dest.Size : row.SourceSize ?? 0, dest.Exists ? dest.LastWriteUtc : row.SourceWriteUtc ?? default,
                row.Action == OperationItemAction.Rename ? null : row.ContentHash, dest.FileId, dest.VolumeSerial))
        {
            FollowFileName = op.Kind is FileOperationKind.Rename or FileOperationKind.Undo,
        };
    }

    private async Task FinishAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep from, OperationItemOutcome outcome, OperationIssue issue,
        string? detail = null, CatalogReconciliation? catalog = null)
    {
        await _store.FinishItemAsync(op.Id, row.Seq, from, outcome, issue, detail, catalog, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AdvanceAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep from, OperationItemStep to, string? hash = null, string? fileId = null)
    {
        if (!await _store.AdvanceAsync(op.Id, row.Seq, from, to, hash, fileId, CancellationToken.None).ConfigureAwait(false))
        {
            throw new JobFailedException("fileop.journal", $"The journal of row {row.Seq} changed while it ran (expected step {from}).", transient: false);
        }
    }

    private async Task<OperationItemStep?> CurrentStepAsync(FileOperationRecord op, OperationItemRecord row)
    {
        var rows = await _store.GetItemsAsync(op.Id, row.Seq - 1, 1, unfinishedOnly: true, CancellationToken.None).ConfigureAwait(false);
        return rows.Count == 1 && rows[0].Seq == row.Seq ? rows[0].Step : null;
    }

    private static string StagingPathOf(FileOperationRecord op, OperationItemRecord row) =>
        Path.Combine(Path.GetDirectoryName(row.DestinationPath!)!, StagingNameOf(op.Id, row.Seq));

    private void TryDeleteStaging(FileOperationRecord op, OperationItemRecord row)
    {
        try
        {
            _fs.DeleteOwnFile(StagingPathOf(op, row), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Staging file of file operation {Operation} row {Seq} could not be removed now; it is removed when the row runs again", op.Id, row.Seq);
        }
    }

    /// <summary>Errors that concern one file. Database errors are not among them: they stop the job (its journal makes it resumable).</summary>
    private static bool IsItemError(Exception ex) =>
        ex is not DatabaseFullException and not JobFailedException and (IOException or UnauthorizedAccessException);

    internal static OperationIssue Classify(Exception ex, OperationItemRecord row)
    {
        const int SharingViolation = 32, LockViolation = 33, NotReady = 21, DiskFull = 112, HandleDiskFull = 39, WriteProtect = 19,
            NotSameDevice = 17, NetNameDeleted = 64, BadNetPath = 53, BadNetName = 67, FileExists = 80, AlreadyExists = 183, FilenameExcedRange = 206;
        if (ex is FileIdentityException)
        {
            return OperationIssue.SourceChanged;
        }

        if (ex is UnauthorizedAccessException)
        {
            return OperationIssue.AccessDenied;
        }

        if (ex is FileNotFoundException)
        {
            return OperationIssue.SourceMissing;
        }

        if (ex is DirectoryNotFoundException)
        {
            return OperationIssue.DestinationUnavailable;
        }

        if (ex is PathTooLongException)
        {
            return OperationIssue.PathTooLong;
        }

        return (ex.HResult & 0xFFFF) switch
        {
            SharingViolation or LockViolation => OperationIssue.Locked,
            DiskFull or HandleDiskFull => OperationIssue.DiskFull,
            WriteProtect => OperationIssue.ReadOnlyStorage,
            NotReady or NetNameDeleted or BadNetPath or BadNetName => OperationIssue.SourceOffline,
            FileExists or AlreadyExists => OperationIssue.DestinationExists,
            FilenameExcedRange => OperationIssue.PathTooLong,
            NotSameDevice => OperationIssue.IoError,
            _ => row.Action == OperationItemAction.Skip ? row.Issue : OperationIssue.IoError,
        };
    }

    private sealed class SourceChangedException : Exception
    {
    }
}
