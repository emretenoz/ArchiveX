using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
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
    private readonly GuardedFileSystem _fs;
    private readonly IContentHasher _hasher;
    private readonly FileOperationOptions _options;
    private readonly ILogger<FileOperationExecutor> _logger;

    /// <summary>CHECK2-006: the Mark-of-the-Web zone recorded at import, for vault copies (whose stored blob carries no zone stream).</summary>
    private readonly Application.Preview.IItemMetadataStore? _metadata;
    private readonly FileOperationHooks _hooks;

    private volatile string? _vaultRoot;

    public FileOperationExecutor(IFileOperationStore store, IFileOperationFileSystem fs, IContentHasher hasher, FileOperationOptions options, ILogger<FileOperationExecutor> logger,
        PathProtection protection,
        Application.Preview.IItemMetadataStore? metadata = null)
        : this(store, fs, hasher, options, logger, protection, new FileOperationHooks(), metadata)
    {
    }

    internal FileOperationExecutor(IFileOperationStore store, IFileOperationFileSystem fs, IContentHasher hasher, FileOperationOptions options,
        ILogger<FileOperationExecutor> logger, PathProtection protection, FileOperationHooks hooks, Application.Preview.IItemMetadataStore? metadata = null)
    {
        _metadata = metadata;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentNullException.ThrowIfNull(protection);
        _fs = new GuardedFileSystem(fs ?? throw new ArgumentNullException(nameof(fs)), protection, () => _vaultRoot);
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

        _vaultRoot = await _store.GetVaultRootAsync(CancellationToken.None).ConfigureAwait(false);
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
            // Not journaled yet: these verified staging copies are discarded, so a cancelled or paused job leaves nothing behind — but
            // only where the original is proven (RA-02). A copy whose original vanished meanwhile is journaled instead, so the next run
            // commits it rather than losing it.
            var keep = new List<StepChange>();
            foreach (var p in prepared)
            {
                if (!await DiscardStagingIfProvenAsync(op, p.Row, p.Hash).ConfigureAwait(false))
                {
                    keep.Add(new StepChange(p.Row.Seq, OperationItemStep.Pending, OperationItemStep.Prepared, p.Hash, p.Id));
                }
            }

            if (keep.Count > 0)
            {
                await _store.AdvanceManyAsync(op.Id, keep, CancellationToken.None).ConfigureAwait(false);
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
                    // RA-02: the staging copy is discarded only when the original is proven; otherwise it may be the only copy left.
                    var proof = await ProveOriginalAsync(row, hash).ConfigureAwait(false);
                    if (proof != OriginalProof.Proven)
                    {
                        await KeepVerifiedStagingAsync(op, row with { ContentHash = hash, DestinationFileId = id }, OperationItemStep.Prepared, hash, id, proof, rollingBack: false)
                            .ConfigureAwait(false);
                        continue;
                    }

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
                var issue = Classify(ex, row);
                if (await DiscardStagingIfProvenAsync(op, row, hash).ConfigureAwait(false))
                {
                    finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared,
                        issue == OperationIssue.DestinationExists ? OperationItemOutcome.Skipped : OperationItemOutcome.Failed, issue, ex.Message));
                }
                else
                {
                    finishes.Add(new RowFinish(row.Seq, OperationItemStep.Prepared, OperationItemOutcome.Blocked, issue, KeptStagingDetail(op, row, ex.Message)));
                }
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
            var currentRow = await CurrentRowAsync(op, row).ConfigureAwait(false);
            if (currentRow is null)
            {
                return;
            }

            OperationItemStep? current = currentRow.Step;
            var issue = Classify(ex, row);
            _logger.LogWarning(ex, "File operation {Operation} row {Seq} failed: {Issue}", op.Id, row.Seq, issue);
            if (current == OperationItemStep.Pending)
            {
                TryDeleteStaging(op, row); // unverified (never journaled): not a copy of anything
            }
            else if (current == OperationItemStep.Prepared && row.Action is OperationItemAction.Copy or OperationItemAction.CopyThenRecycle
                && !await DiscardStagingIfProvenAsync(op, row, currentRow.ContentHash).ConfigureAwait(false))
            {
                // RA-02: the verified staging copy may be the only one left (the commit failed and the original is not provably intact).
                await FinishKeepingStagingAsync(op, row, current.Value, issue, ex.Message).ConfigureAwait(false);
                return;
            }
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
        if (step is OperationItemStep.Prepared or OperationItemStep.Committed && !await DestinationReachableAsync(op, row, step).ConfigureAwait(false))
        {
            return;
        }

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
                    // A staging file that no longer verifies after a restart is discarded and the row starts again — when the original is
                    // there to copy again (RA-02). Otherwise the damaged file is all that is left of the content: kept, and the row stops.
                    if (await ProveOriginalAsync(row, hash).ConfigureAwait(false) != OriginalProof.Proven)
                    {
                        await FinishKeepingStagingAsync(op, row, step, OperationIssue.VerificationFailed,
                            "After a restart ArchiveX's copy no longer matches the content it was verified with, and the original is not available to copy again.")
                            .ConfigureAwait(false);
                        return;
                    }

                    _fs.DeleteOwnFile(staging, stagingId);
                    await AdvanceAsync(op, row, OperationItemStep.Prepared, OperationItemStep.Pending).ConfigureAwait(false);
                    await TransferAsync(op, row with { Step = OperationItemStep.Pending, ContentHash = null, DestinationFileId = null }, bytes, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (destFacts.Exists)
                {
                    // Another file took the name. The verified staging copy is discarded only when the original is proven (RA-02).
                    var proof = await ProveOriginalAsync(row, hash).ConfigureAwait(false);
                    if (proof != OriginalProof.Proven)
                    {
                        await KeepVerifiedStagingAsync(op, row with { ContentHash = hash, DestinationFileId = stagingId }, step, hash!, stagingId, proof, rollingBack: false)
                            .ConfigureAwait(false);
                        return;
                    }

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
                // SR-06: an interrupted run may have kept the verified copy under "name (n).ext" before the journal knew.
                if (await FinishFoundKeptCopyAsync(op, row with { ContentHash = hash, DestinationFileId = stagingId }, step, rollingBack: false).ConfigureAwait(false))
                {
                    return;
                }

                destFacts = _fs.Probe(dest);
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
        string? notInRecycleBin = null;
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

                var volume = BinVolumeOf(row.SourcePath!);
                if (await BinLatchedAsync(op, volume).ConfigureAwait(false))
                {
                    // RA-06: an earlier file of this drive did not arrive in the Recycle Bin; no further file of the drive is sent there.
                    await FinishAsync(op, row, step, OperationItemOutcome.SourceKept, OperationIssue.NotInRecycleBin, BinLatchedMoveDetail, AddCopy(op, row)).ConfigureAwait(false);
                    return;
                }

                var result = _fs.CanRecycle(row.SourcePath!) ? _fs.Recycle(row.SourcePath!) : RecycleResult.Unavailable;
                if (result == RecycleResult.NotFoundInRecycleBin && !_fs.Probe(row.SourcePath!).Exists)
                {
                    // RA-06: gone, but not into the Recycle Bin. The verified copy is the content now; say so instead of "recycled", and
                    // stop sending this drive's files to the Recycle Bin for the rest of the operation.
                    LatchBin(op, volume);
                    notInRecycleBin = NotInBinMoveDetail;
                }
                else if (result != RecycleResult.Recycled)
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
            await FinishMovedAsync(op, row, step, notInRecycleBin, notInRecycleBin is null ? OperationIssue.None : OperationIssue.NotInRecycleBin).ConfigureAwait(false);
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
        var problem = RevalidateSource(row);
        if (_fs.Probe(staging).Exists)
        {
            // Left by an interrupted attempt of this very row (the name is unique to it). It was never journaled as verified, so it is
            // discarded when the original is at its place and unchanged — and kept when it is not (RA-02): it may hold the only content.
            if (problem != OperationIssue.None)
            {
                await FinishAsync(op, row, step, Skipped(problem), problem,
                    KeptStagingDetail(op, row, "A copy from an interrupted attempt (not verified) exists.")).ConfigureAwait(false);
                return null;
            }

            _fs.DeleteOwnFile(staging, null);
        }

        if (problem != OperationIssue.None)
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
        var volume = BinVolumeOf(row.SourcePath!);
        if ((step == OperationItemStep.Pending || (step == OperationItemStep.Prepared && _fs.Probe(row.SourcePath!).Exists))
            && await BinLatchedAsync(op, volume).ConfigureAwait(false))
        {
            // RA-06: an earlier file of this drive did not arrive in the Recycle Bin; this one is not sent there (nothing is touched).
            await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.NotInRecycleBin, BinLatchedDuplicateDetail).ConfigureAwait(false);
            return;
        }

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

        string? duplicateNotInBin = null;
        if (step == OperationItemStep.Prepared)
        {
            var source = _fs.Probe(row.SourcePath!);
            if (source.Exists)
            {
                var result = _fs.CanRecycle(row.SourcePath!) ? _fs.Recycle(row.SourcePath!) : RecycleResult.Unavailable;
                if (result == RecycleResult.NotFoundInRecycleBin && !_fs.Probe(row.SourcePath!).Exists)
                {
                    // RA-06: gone, but not into the Recycle Bin. Its duplicate was verified just before, so the content is kept there. No
                    // further file of this drive is sent to the Recycle Bin in this operation.
                    LatchBin(op, volume);
                    duplicateNotInBin = NotInBinDuplicateDetail;
                }
                else if (result != RecycleResult.Recycled)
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
            await FinishAsync(op, row, step, OperationItemOutcome.Succeeded, duplicateNotInBin is null ? OperationIssue.None : OperationIssue.NotInRecycleBin, duplicateNotInBin,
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
                if (row.Action is OperationItemAction.Copy or OperationItemAction.CopyThenRecycle && _fs.Probe(StagingPathOf(op, row)).Exists)
                {
                    // An unjournaled copy from an interrupted attempt: discarded when the original is at its place and unchanged, kept
                    // otherwise (RA-02).
                    if (RevalidateSource(row) != OperationIssue.None)
                    {
                        await FinishAsync(op, row, step, OperationItemOutcome.NotStarted, OperationIssue.None,
                            KeptStagingDetail(op, row, "A copy from an interrupted attempt (not verified) exists.")).ConfigureAwait(false);
                        return;
                    }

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
        if (step is OperationItemStep.Prepared or OperationItemStep.Committed && !await DestinationReachableAsync(op, row, step).ConfigureAwait(false))
        {
            return;
        }

        // Check #2 final re-audit (RA-02): an uncommitted staging copy is ArchiveX's alone, but it is not always disposable. At
        // Prepared it is the verified copy of the content; it is deleted only when the original is proven. Otherwise it is committed
        // and recorded (or, if it no longer verifies, left where it is), and the row ends saying so.
        if (_fs.Probe(staging).Exists)
        {
            var proof = await ProveOriginalAsync(row, row.ContentHash).ConfigureAwait(false);
            if (proof == OriginalProof.Proven)
            {
                _fs.DeleteOwnFile(staging, row.DestinationFileId);
            }
            else if (step == OperationItemStep.Prepared)
            {
                if (await StagingVerifiesAsync(staging, row.DestinationFileId, row.ContentHash, row.SourceSize).ConfigureAwait(false))
                {
                    await KeepVerifiedStagingAsync(op, row, step, row.ContentHash!, row.DestinationFileId, proof, rollingBack: true).ConfigureAwait(false);
                }
                else
                {
                    await FinishKeepingStagingAsync(op, row, step, OperationIssue.VerificationFailed,
                        "The original is not provably intact and ArchiveX's copy no longer matches the content it was verified with.").ConfigureAwait(false);
                }

                return;
            }
        }

        if (step == OperationItemStep.SourceRemoved)
        {
            await FinishMovedAsync(op, row, step, "The original was already in the Recycle Bin, so the move was completed instead of rolled back.").ConfigureAwait(false);
            return;
        }

        var destFacts = _fs.Probe(dest);
        var ours = destFacts.IsRegularFile && row.DestinationFileId is not null && destFacts.FileId == row.DestinationFileId;
        if (!ours)
        {
            // SR-06: an interrupted roll-back (or run) may have kept the verified copy under "name (n).ext" before the journal knew.
            if (await FinishFoundKeptCopyAsync(op, row, step, rollingBack: true).ConfigureAwait(false))
            {
                return;
            }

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

        var original = await ProveOriginalAsync(row, row.ContentHash).ConfigureAwait(false);
        if (row.Action == OperationItemAction.CopyThenRecycle && original == OriginalProof.Missing)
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
        // the only one holding that content): it is kept and recorded as a completed copy instead. RA-02: "unchanged" includes a re-hash
        // against the verified SHA-256, so an in-place rewrite that kept the size and write time is not mistaken for the original.
        if (original != OriginalProof.Proven)
        {
            var why = original switch
            {
                OriginalProof.Missing => "The original was no longer at its old place, so the verified copy was kept instead of rolled back.",
                OriginalProof.Offline => "The original's drive is not connected, so the verified copy was kept instead of rolled back.",
                _ => "The original changed after it was copied, so the verified copy was kept instead of rolled back.",
            };

            // A move whose original may still exist (changed, or on a drive that is not connected) ends with both files: reported as
            // "copied, original kept", not as moved.
            var outcome = row.Action == OperationItemAction.CopyThenRecycle ? OperationItemOutcome.SourceKept : OperationItemOutcome.Succeeded;
            var issue = outcome != OperationItemOutcome.SourceKept ? OperationIssue.None
                : original == OriginalProof.Offline ? OperationIssue.SourceOffline : OperationIssue.SourceChanged;
            await FinishAsync(op, row, step, outcome, issue, why, AddCopy(op, row)).ConfigureAwait(false);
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

        if (zone is >= ZoneIdentifier.Internet && !ZoneIdentifier.Write(staging, zone.Value))
        {
            // Final re-audit §4 (CHECK2-006 residual): no longer silent. The destination file system has no alternate data streams
            // (FAT, exFAT, some network shares), so Windows cannot warn before the copy is opened; recorded, row by row.
            _logger.LogWarning("File operation {Operation} row {Seq}: the Mark of the Web (zone {Zone}) could not be written on the copy", op.Id, row.Seq, zone.Value);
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

    // ================================================================== RA-02: never delete the last copy

    /// <summary>What is known about the original when ArchiveX considers deleting one of its own copies of it.</summary>
    private enum OriginalProof
    {
        /// <summary>At its place, unchanged, and (when the copy's verified SHA-256 is known) re-hashed to it: a second valid copy.</summary>
        Proven,

        /// <summary>Not at its place, and its drive is reachable.</summary>
        Missing,

        /// <summary>Not at its place because its drive (or share) is not reachable: it may still exist.</summary>
        Offline,

        /// <summary>Something is at its place, but it is not provably the content that was copied (changed, a link, unreadable).</summary>
        Unproven,
    }

    /// <summary>
    /// Check #2 final re-audit (RA-02): the one condition under which ArchiveX deletes a copy it made of a row's content — a staging
    /// file or a committed copy. The original must be a regular file at its place, match the size, write time and file id the plan
    /// recorded and, when <paramref name="verifiedHash"/> is known, re-hash to it (an in-place rewrite with the old size and write time
    /// is caught only that way). Anything else is not proof, and the copy is kept.
    /// </summary>
    private async Task<OriginalProof> ProveOriginalAsync(OperationItemRecord row, string? verifiedHash)
    {
        try
        {
            var facts = _fs.Probe(row.SourcePath!);
            if (!facts.Exists)
            {
                return RootReachable(row.SourcePath!) ? OriginalProof.Missing : OriginalProof.Offline;
            }

            if (!facts.IsRegularFile || facts.IsLink || facts.IsReparsePoint || SourceChanged(row, facts))
            {
                return OriginalProof.Unproven;
            }

            return verifiedHash is null || await HashEqualsAsync(row.SourcePath!, verifiedHash).ConfigureAwait(false) ? OriginalProof.Proven : OriginalProof.Unproven;
        }
        catch (Exception ex) when (IsItemError(ex))
        {
            _logger.LogWarning(ex, "The original of a file operation row could not be read back; ArchiveX's copy is kept");
            return OriginalProof.Unproven;
        }
    }

    /// <summary>
    /// Check #2 safety re-audit (RA-02 residual): a row at Prepared or Committed has a verified copy at the destination (staging or
    /// committed). When the destination folder cannot be reached, "no file there" proves nothing, so the row is never finished as if
    /// nothing of ArchiveX's existed. The destination's drive not connected: the job stops (transient; nothing changed, the row resumes
    /// or rolls back when the drive is back). The drive there but the folder gone (moved or deleted): the row ends Blocked, naming where
    /// the copy was. Returns true when the destination is reachable.
    /// </summary>
    private async Task<bool> DestinationReachableAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep step)
    {
        var folder = Path.GetDirectoryName(row.DestinationPath!)!;
        bool present;
        try
        {
            present = _fs.Probe(folder) is { Exists: true, IsDirectory: true };
        }
        catch (Exception ex) when (IsItemError(ex))
        {
            _logger.LogWarning(ex, "File operation {Operation} row {Seq}: the destination folder could not be read", op.Id, row.Seq);
            present = false;
        }

        if (present)
        {
            return true;
        }

        var where = step == OperationItemStep.Prepared ? StagingPathOf(op, row) : row.DestinationPath!;
        if (!RootReachable(row.DestinationPath!))
        {
            throw new JobFailedException("fileop.destinationoffline",
                string.Create(CultureInfo.InvariantCulture,
                    $"The destination drive is not connected. ArchiveX's verified copy may be on it (\"{where}\"), so nothing was deleted or recorded. Connect the drive, then resume or roll back again."),
                transient: true);
        }

        await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationUnavailable,
            string.Create(CultureInfo.InvariantCulture,
                $"The destination folder is no longer there (moved or deleted). ArchiveX's verified copy was \"{where}\"; nothing was deleted.")).ConfigureAwait(false);
        return false;
    }

    /// <summary>The staging file is the one this row journaled (its file id, size) and still has the verified SHA-256.</summary>
    private async Task<bool> StagingVerifiesAsync(string staging, string? stagingId, string? hash, long? size)
    {
        try
        {
            var facts = _fs.Probe(staging);
            if (!facts.IsRegularFile || hash is null || facts.Size != (size ?? -1) || (stagingId is not null ? facts.FileId != stagingId : facts.FileId is not null))
            {
                return false;
            }

            return await HashEqualsAsync(staging, hash).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsItemError(ex))
        {
            return false;
        }
    }

    /// <summary>Deletes the row's staging file only when the original is proven (RA-02). False when the staging file was kept.</summary>
    private async Task<bool> DiscardStagingIfProvenAsync(FileOperationRecord op, OperationItemRecord row, string? verifiedHash)
    {
        var staging = StagingPathOf(op, row);
        if (!_fs.Probe(staging).Exists)
        {
            return true;
        }

        if (await ProveOriginalAsync(row, verifiedHash).ConfigureAwait(false) != OriginalProof.Proven)
        {
            _logger.LogWarning("File operation {Operation} row {Seq}: the original is not provably intact, so ArchiveX's copy {Staging} was kept", op.Id, row.Seq, staging);
            return false;
        }

        TryDeleteStaging(op, row);
        return true;
    }

    private static string KeptStagingDetail(FileOperationRecord op, OperationItemRecord row, string? reason) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{(string.IsNullOrWhiteSpace(reason) ? string.Empty : reason.TrimEnd() + " ")}Nothing was deleted: the original is not provably intact, so ArchiveX's copy was kept as \"{StagingPathOf(op, row)}\".");

    /// <summary>Ends the row keeping its staging file where it is (it could not be verified or committed), and says where it is.</summary>
    private Task FinishKeepingStagingAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep step, OperationIssue issue, string reason) =>
        FinishAsync(op, row, step, OperationItemOutcome.Blocked, issue, KeptStagingDetail(op, row, reason));

    /// <summary>
    /// RA-02: a verified staging copy whose original is not proven may be the only copy of the content. It gets its final name — or,
    /// when another file has that name, the next free "name (n).ext" in the same folder (never an overwrite) — and the row ends
    /// recording it: a move whose original is gone is completed; otherwise the copy is recorded and the original is left alone.
    /// </summary>
    private async Task KeepVerifiedStagingAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep step, string hash, string? stagingId,
        OriginalProof original, bool rollingBack)
    {
        var final = FreeNameFor(row.DestinationPath!);
        if (final is null)
        {
            await FinishKeepingStagingAsync(op, row, step, OperationIssue.DestinationExists, "No free name was found next to the destination.").ConfigureAwait(false);
            return;
        }

        _fs.MoveNoReplace(StagingPathOf(op, row), final, stagingId);
        _hooks.At?.Invoke(op.Id, row.Seq, "kept");
        await FinishKeptCopyAsync(op, row, step, final, hash, stagingId, original, rollingBack).ConfigureAwait(false);
    }

    /// <summary>Ends the row recording the verified copy kept at <paramref name="final"/> (see <see cref="KeepVerifiedStagingAsync"/>).</summary>
    private async Task FinishKeptCopyAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep step, string final, string hash, string? stagingId,
        OriginalProof original, bool rollingBack)
    {
        var kept = row with { DestinationPath = final, ContentHash = hash, DestinationFileId = stagingId };
        var instead = rollingBack ? " instead of rolled back" : string.Empty;
        var savedAs = string.Equals(final, row.DestinationPath, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $" It was saved as \"{Path.GetFileName(final)}\" because another file has the planned name.");
        switch (original)
        {
            case OriginalProof.Missing when row.Action == OperationItemAction.CopyThenRecycle:
                await FinishAsync(op, kept, step, OperationItemOutcome.Succeeded, OperationIssue.None,
                    $"The original was no longer at its old place, so the verified copy was kept and the move completed{instead}.{savedAs}", MovedCatalog(op, kept)).ConfigureAwait(false);
                return;
            case OriginalProof.Missing:
                await FinishAsync(op, kept, step, OperationItemOutcome.Succeeded, OperationIssue.None,
                    $"The original was no longer at its old place, so the verified copy was kept{instead}.{savedAs}", AddCopy(op, kept)).ConfigureAwait(false);
                return;
            case OriginalProof.Offline:
                await FinishAsync(op, kept, step, row.Action == OperationItemAction.CopyThenRecycle ? OperationItemOutcome.SourceKept : OperationItemOutcome.Succeeded,
                    row.Action == OperationItemAction.CopyThenRecycle ? OperationIssue.SourceOffline : OperationIssue.None,
                    $"The original's drive is not connected, so the verified copy was kept{instead} and the original was not touched.{savedAs}", AddCopy(op, kept)).ConfigureAwait(false);
                return;
            default:
                // Not catalogued: the next scan indexes the copy (as on the forward path when the original changed after copying).
                await FinishAsync(op, kept, step, OperationItemOutcome.SourceKept, OperationIssue.SourceChanged,
                    $"The original changed after it was copied, so the verified copy (with the earlier content) was kept{instead} and the original was not touched.{savedAs}")
                    .ConfigureAwait(false);
                return;
        }
    }

    /// <summary>
    /// Check #2 safety re-audit (SR-06): a crash between keeping the verified staging copy under a free name (<see cref="KeepVerifiedStagingAsync"/>)
    /// and the journal write leaves the row at Prepared with neither a staging file nor its copy at the planned name. On re-entry the kept
    /// copy is looked for beside the planned name — "name (n).ext", the only names it can have — and recognised by its file id (or, on a
    /// volume without file ids, its size) <b>and</b> the verified SHA-256. When found, the row ends exactly as the run without the crash
    /// would have ended it (the copy reported by name and catalogued). Returns false when no kept copy exists (nothing was done).
    /// </summary>
    private async Task<bool> FinishFoundKeptCopyAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep step, bool rollingBack)
    {
        if (step != OperationItemStep.Prepared || row.ContentHash is not { } hash
            || await FindKeptCopyAsync(row, row.DestinationFileId, hash).ConfigureAwait(false) is not { } kept)
        {
            return false;
        }

        var proof = await ProveOriginalAsync(row, hash).ConfigureAwait(false);
        if (proof == OriginalProof.Proven)
        {
            if (row.DestinationFileId is null)
            {
                // Without a file id the copy is known by its content only; ArchiveX does not delete it.
                await FinishAsync(op, row, step, OperationItemOutcome.Blocked, OperationIssue.DestinationExists,
                    string.Create(CultureInfo.InvariantCulture,
                        $"An interrupted run kept ArchiveX's verified copy as \"{Path.GetFileName(kept)}\"; the original is in place as well. Nothing was deleted.")).ConfigureAwait(false);
                return true;
            }

            // The original is back and verified (for example its drive was reconnected): as with a staging copy, ArchiveX's own copy is
            // a second copy and is removed (by its file id), then the row ends as it would have without the interruption.
            _fs.DeleteOwnFile(kept, row.DestinationFileId);
            if (rollingBack)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.RolledBack, OperationIssue.None).ConfigureAwait(false);
                return true;
            }

            if (_fs.Probe(row.DestinationPath!).Exists)
            {
                await FinishAsync(op, row, step, OperationItemOutcome.Skipped, OperationIssue.DestinationExists).ConfigureAwait(false);
                return true;
            }

            return false; // the planned name is free again: the row starts again from the proven original
        }

        _logger.LogWarning("File operation {Operation} row {Seq}: found ArchiveX's verified copy kept as {Kept} by an interrupted run", op.Id, row.Seq, kept);
        await FinishKeptCopyAsync(op, row, step, kept, hash, row.DestinationFileId, proof, rollingBack).ConfigureAwait(false);
        return true;
    }

    /// <summary>SR-06: ArchiveX's verified copy of the row under a "name (n).ext" next to the planned name, or null.</summary>
    private async Task<string?> FindKeptCopyAsync(OperationItemRecord row, string? fileId, string hash)
    {
        var dest = row.DestinationPath!;
        var folder = Path.GetDirectoryName(dest)!;
        var stem = Path.GetFileNameWithoutExtension(dest);
        var extension = Path.GetExtension(dest);
        List<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(folder, stem + " (*)" + extension, new EnumerationOptions
            {
                AttributesToSkip = 0,
                IgnoreInaccessible = true,
                MatchType = MatchType.Simple,
                MatchCasing = MatchCasing.CaseInsensitive,
            }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        foreach (var path in candidates)
        {
            var name = Path.GetFileName(path);
            var number = name.Length > stem.Length + extension.Length + 3 ? name[(stem.Length + 2)..(name.Length - extension.Length - 1)] : string.Empty;
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 2 or > 9_999)
            {
                continue;
            }

            var facts = _fs.Probe(path);
            if (!facts.IsRegularFile || facts.IsLink || facts.Size != (row.SourceSize ?? -1)
                || (fileId is not null ? !string.Equals(facts.FileId, fileId, StringComparison.Ordinal) : facts.FileId is not null))
            {
                continue;
            }

            if (await HashEqualsAsync(path, hash).ConfigureAwait(false))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>The destination path if free, else the first free "name (n).ext" beside it (the keep-both convention of the planner).</summary>
    private string? FreeNameFor(string destination)
    {
        if (!_fs.Probe(destination).Exists)
        {
            return destination;
        }

        var folder = Path.GetDirectoryName(destination)!;
        var stem = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        for (var n = 2; n <= 9_999; n++)
        {
            var candidate = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{stem} ({n}){extension}"));
            if (!_fs.Probe(candidate).Exists)
            {
                return candidate;
            }
        }

        return null;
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

    // ================================================================== RA-06: Recycle Bin latch

    internal const string NotInBinMoveDetail =
        "Windows reported the original as recycled, but it is not in the Recycle Bin: it may have been deleted permanently by a Windows setting. The verified copy at the destination holds its content.";

    internal const string NotInBinDuplicateDetail =
        "Windows reported the duplicate as recycled, but it is not in the Recycle Bin: it may have been deleted permanently by a Windows setting. The copy that was kept holds the same verified content.";

    internal const string BinLatchedMoveDetail =
        "An earlier file from this drive was not found in the Recycle Bin after Windows reported it recycled, so ArchiveX sent no further files from this drive to the Recycle Bin. The original was kept; the verified copy is at the destination.";

    internal const string BinLatchedDuplicateDetail =
        "An earlier file from this drive was not found in the Recycle Bin after Windows reported it recycled, so ArchiveX sent no further files from this drive to the Recycle Bin. This copy was not touched.";

    /// <summary>Drives (volume paths) of one run of an operation on which a "recycled" file was not found in the Recycle Bin.</summary>
    private sealed class BinLatch
    {
        public HashSet<string> Volumes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Loaded { get; set; }
    }

    /// <summary>Per run: keyed by the operation record the run loaded (a new record each run), released with it.</summary>
    private readonly ConditionalWeakTable<FileOperationRecord, BinLatch> _binLatches = new();

    /// <summary>The volume a file is on (a mount point folder is its own volume), as the latch key.</summary>
    private string BinVolumeOf(string path)
    {
        try
        {
            if (_fs.GetVolume(path)?.VolumePath is { Length: > 0 } volume)
            {
                return volume;
            }
        }
        catch (Exception ex) when (IsItemError(ex))
        {
            _logger.LogDebug(ex, "Volume of {Path} could not be read; its root is used", path);
        }

        return Path.GetPathRoot(Path.GetFullPath(path)) ?? path;
    }

    private void LatchBin(FileOperationRecord op, string volume)
    {
        _logger.LogWarning("File operation {Operation}: a file of {Volume} was not found in the Recycle Bin; no further file of that drive is sent there", op.Id, volume);
        var latch = _binLatches.GetValue(op, static _ => new BinLatch());
        lock (latch)
        {
            latch.Volumes.Add(volume);
        }
    }

    /// <summary>
    /// RA-06: true when a file of <paramref name="volume"/> was not found in the Recycle Bin earlier in this operation: in this run, or
    /// (read once from the journal) in an earlier run before an interruption.
    /// </summary>
    private async Task<bool> BinLatchedAsync(FileOperationRecord op, string volume)
    {
        var latch = _binLatches.GetValue(op, static _ => new BinLatch());
        if (!latch.Loaded)
        {
            var earlier = new List<string>();
            if (op.Counts.Total - op.Counts.Unfinished > 0)
            {
                var after = -1;
                while (true)
                {
                    var rows = await _store.GetItemsAsync(op.Id, after, 1000, unfinishedOnly: false, CancellationToken.None).ConfigureAwait(false);
                    if (rows.Count == 0)
                    {
                        break;
                    }

                    earlier.AddRange(rows.Where(r => r.OutcomeIssue == OperationIssue.NotInRecycleBin && r.SourcePath is not null).Select(r => BinVolumeOf(r.SourcePath!)));
                    after = rows[^1].Seq;
                }
            }

            lock (latch)
            {
                latch.Volumes.UnionWith(earlier);
                latch.Loaded = true;
            }
        }

        lock (latch)
        {
            return latch.Volumes.Contains(volume);
        }
    }

    // ================================================================== journal helpers

    private static AddLocation? AddCopy(FileOperationRecord op, OperationItemRecord row) =>
        op.DestinationSourceId is { } ds && row.ItemId is { } item && row.ContentHash is { } hash
            ? new AddLocation(item, row.DestinationPath!, ds, new NewFileFacts(row.SourceSize ?? 0, row.SourceWriteUtc ?? default, hash, row.DestinationFileId, null))
            : null;

    private async Task FinishMovedAsync(FileOperationRecord op, OperationItemRecord row, OperationItemStep from, string? detail = null, OperationIssue issue = OperationIssue.None) =>
        await FinishAsync(op, row, from, OperationItemOutcome.Succeeded, issue, detail, MovedCatalog(op, row)).ConfigureAwait(false);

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

    private async Task<OperationItemStep?> CurrentStepAsync(FileOperationRecord op, OperationItemRecord row) =>
        (await CurrentRowAsync(op, row).ConfigureAwait(false))?.Step;

    /// <summary>The row as the journal has it now, or null when it is already finished.</summary>
    private async Task<OperationItemRecord?> CurrentRowAsync(FileOperationRecord op, OperationItemRecord row)
    {
        var rows = await _store.GetItemsAsync(op.Id, row.Seq - 1, 1, unfinishedOnly: true, CancellationToken.None).ConfigureAwait(false);
        return rows.Count == 1 && rows[0].Seq == row.Seq ? rows[0] : null;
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

        if (ex is ProtectedLocationException)
        {
            return OperationIssue.ProtectedLocation;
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
