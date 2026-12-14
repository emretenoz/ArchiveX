using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Phase 19 plans and journals (schema 12, ADR-143/146). Every method is one short <c>BEGIN IMMEDIATE</c> transaction; none is
/// held during file I/O. Step changes are conditional on the step the caller saw, so a replayed or raced call changes nothing. A row's
/// final step and its catalog change commit together: the catalog never claims a move that the journal does not, and vice versa.
/// </summary>
public sealed class SqliteFileOperationStore : IFileOperationStore
{
    private const int PlanBatch = 2_000;

    private const string ItemColumns = """
        operation_id, seq, item_id, location_id, display_name, action, planned_issue, renamed, source_path, source_source_id, source_size,
        source_write_utc, source_file_id, source_volume_serial, destination_path, keep_path, expected_hash, step, content_hash,
        destination_file_id, outcome, issue, detail, finished_utc, destination_source_id
        """;

    private const string OperationColumns = """
        o.id, o.kind, o.state, o.conflict_policy, o.destination, o.destination_source_id, o.item_count, o.bytes_planned, o.created_utc,
        o.approved_utc, o.finished_utc, o.job_id, o.rollback_requested, o.reverses_operation_id,
        (SELECT r.kind FROM FileOperations r WHERE r.id = o.reverses_operation_id),
        (SELECT u.id FROM FileOperations u WHERE u.reverses_operation_id = o.id AND u.state <> 3),
        (SELECT u.state FROM FileOperations u WHERE u.reverses_operation_id = o.id AND u.state <> 3)
        """;

    // Phase 20 command model (OperationCommands.IsReversible, pinned by FileOperationContractTests): a succeeded same-volume rename row
    // of a move, bulk rename or undo can be reversed; any other row that changed the disk (succeeded, or a move that kept its original)
    // cannot.
    private const string ReversalCounts = """
        SELECT coalesce(sum(CASE WHEN $k IN (2, 4, 5) AND action = 2 AND outcome = 1 THEN 1 ELSE 0 END), 0),
               coalesce(sum(CASE WHEN outcome IN (1, 6) AND NOT ($k IN (2, 4, 5) AND action = 2 AND outcome = 1) THEN 1 ELSE 0 END), 0)
        FROM FileOperationItems WHERE operation_id = $id
        """;

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;
    private readonly IAppPaths _paths;
    private readonly ILogger<SqliteFileOperationStore> _logger;

    public SqliteFileOperationStore(SqliteExecutor db, IClock clock, IAppPaths paths, ILogger<SqliteFileOperationStore> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Test seam: runs inside the final-step transaction before it commits (database failure injection).</summary>
    internal Action<Guid, int>? BeforeFinishCommit { get; set; }

    // ------------------------------------------------------------------ planning reads

    public Task<IReadOnlyList<OperationCandidate>> LoadCandidatesAsync(IReadOnlyList<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var ids = JsonSerializer.Serialize(itemIds.Select(i => i.ToDb()));
        return _db.ReadAsync<IReadOnlyList<OperationCandidate>>(
            c =>
            {
                var items = new Dictionary<string, (string Name, bool Trashed, List<CandidateLocation> Locations)>(StringComparer.Ordinal);
                using var command = c.Command(null, """
                    SELECT i.id, i.display_name, i.trashed_utc IS NOT NULL, l.id, l.kind, l.source_id, l.path, l.blob_hash, l.availability,
                           l.size_bytes, l.last_write_utc,
                           CASE WHEN l.content_hash IS NOT NULL AND l.hashed_size = l.size_bytes AND l.hashed_write_utc IS l.last_write_utc
                                THEN l.content_hash END,
                           l.file_id, l.volume_serial
                    FROM LibraryItems i LEFT JOIN FileLocations l ON l.item_id = i.id AND l.excluded_by IS NULL
                    WHERE i.id IN (SELECT value FROM json_each($ids))
                    ORDER BY i.id, l.kind DESC, l.added_utc, l.id
                    """, ("$ids", ids));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetString(0);
                    if (!items.TryGetValue(id, out var entry))
                    {
                        entry = (r.GetString(1), r.GetInt64(2) != 0, []);
                        items[id] = entry;
                    }

                    if (r.IsDBNull(3))
                    {
                        continue;
                    }

                    entry.Locations.Add(new CandidateLocation(r.GetString(3).ToGuid(), (StorageKind)r.GetInt32(4), r.GetNullableString(5)?.ToGuid(),
                        r.GetNullableString(6), r.GetNullableString(7), (AvailabilityStatus)r.GetInt32(8), r.GetInt64(9), r.GetNullableInt64(10)?.ToTime())
                    {
                        CurrentHash = r.GetNullableString(11),
                        FileId = r.GetNullableString(12),
                        VolumeSerial = r.GetNullableInt64(13),
                    });
                }

                return items.Select(kv => new OperationCandidate(kv.Key.ToGuid(), kv.Value.Name, kv.Value.Trashed, kv.Value.Locations)).ToList();
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<OperationSourceInfo>> ListSourcesAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<OperationSourceInfo>>(
            c =>
            {
                var list = new List<OperationSourceInfo>();
                using var command = c.Command(null, "SELECT id, root_path, storage_state, is_read_only FROM Sources");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new OperationSourceInfo(r.GetString(0).ToGuid(), r.GetString(1), (SourceState)r.GetInt32(2),
                        r.GetNullableInt64(3) is { } ro ? ro != 0 : null));
                }

                return list;
            },
            cancellationToken);

    public Task<ArchiveX.Application.Sources.ExclusionSettings> GetExclusionSettingsAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => SqliteSourceService.ReadSettings(c, null, sourceId), cancellationToken);

    public Task<string> GetVaultRootAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.VaultRoot(c, null, _paths), cancellationToken);

    public Task<IReadOnlySet<string>> FindCataloguedPathKeysAsync(IReadOnlyCollection<string> pathKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pathKeys);
        var keys = JsonSerializer.Serialize(pathKeys);
        return _db.ReadAsync<IReadOnlySet<string>>(
            c =>
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                using var command = c.Command(null, "SELECT path_key FROM FileLocations WHERE kind = 2 AND path_key IN (SELECT value FROM json_each($k))", ("$k", keys));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    found.Add(r.GetString(0));
                }

                return found;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<SurvivorCopy>> FindSurvivorsAsync(string hash, IReadOnlyCollection<Guid> excludedLocations, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        ArgumentNullException.ThrowIfNull(excludedLocations);
        var excluded = JsonSerializer.Serialize(excludedLocations.Select(i => i.ToDb()));
        return _db.ReadAsync<IReadOnlyList<SurvivorCopy>>(
            c =>
            {
                var list = new List<SurvivorCopy>();
                var vault = LibrarySettings.VaultRoot(c, null, _paths);
                // A vault blob counts while an active item still uses it (the vault's own retention may remove an unused one).
                using (var command = c.Command(null, """
                    SELECT b.relative_path FROM ManagedBlobs b
                    WHERE b.hash = $h AND EXISTS (SELECT 1 FROM FileLocations ml JOIN LibraryItems mi ON mi.id = ml.item_id
                                                  WHERE ml.kind = 1 AND ml.blob_hash = b.hash AND mi.trashed_utc IS NULL)
                    """, ("$h", hash)))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        list.Add(new SurvivorCopy(Path.Combine(vault, r.GetString(0).Replace('/', Path.DirectorySeparatorChar)), Managed: true, LocationId: null));
                    }
                }

                using (var command = c.Command(null, """
                    SELECT l.id, l.path FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                    JOIN Sources s ON s.id = l.source_id
                    WHERE l.content_hash = $h AND l.kind = 2 AND l.excluded_by IS NULL AND l.availability = 1 AND i.trashed_utc IS NULL AND s.storage_state = 1
                      AND l.hashed_size = l.size_bytes AND l.hashed_write_utc IS l.last_write_utc
                      AND l.id NOT IN (SELECT value FROM json_each($x))
                    ORDER BY l.added_utc, l.id
                    """, ("$h", hash), ("$x", excluded)))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        list.Add(new SurvivorCopy(r.GetString(1), Managed: false, r.GetString(0).ToGuid()));
                    }
                }

                return list;
            },
            cancellationToken);
    }

    // ------------------------------------------------------------------ plan lifecycle

    public async Task SavePlanAsync(FileOperationPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var first = true;
        foreach (var chunk in plan.Items.Chunk(PlanBatch).DefaultIfEmpty([]))
        {
            var isFirst = first;
            first = false;
            await _db.WriteAsync(
                (c, tx) =>
                {
                    if (isFirst)
                    {
                        // The header is written with the first rows; it stays Planned (never executable) until approval, so a plan
                        // whose later chunks failed to save is only ever discarded, never run with missing rows.
                        try
                        {
                            c.Execute(tx, """
                                INSERT INTO FileOperations (id, kind, state, conflict_policy, destination, destination_source_id, item_count, bytes_planned, created_utc,
                                    reverses_operation_id)
                                VALUES ($id, $k, 0, $p, $d, $ds, $n, $b, $t, $rev)
                                """,
                                ("$id", plan.Id.ToDb()), ("$k", (int)plan.Kind), ("$p", (int)plan.Policy), ("$d", plan.Destination),
                                ("$ds", plan.DestinationSourceId?.ToDb()), ("$n", plan.Items.Count), ("$b", plan.BytesPlanned), ("$t", plan.CreatedUtc.ToDb()),
                                ("$rev", plan.ReversesOperationId?.ToDb()));
                        }
                        catch (SqliteException ex) when (ex.IsUniqueViolation() && plan.ReversesOperationId is not null)
                        {
                            // Schema 13 allows one live undo per operation: two undo plans of the same operation can never both exist.
                            throw new DuplicateReversalException("This operation already has an undo.", ex);
                        }
                    }

                    foreach (var i in chunk)
                    {
                        c.Execute(tx, """
                            INSERT INTO FileOperationItems (operation_id, seq, item_id, location_id, display_name, action, planned_issue, renamed,
                                source_path, source_source_id, source_size, source_write_utc, source_file_id, source_volume_serial,
                                destination_path, keep_path, expected_hash, destination_source_id)
                            VALUES ($op, $seq, $item, $loc, $name, $a, $issue, $ren, $sp, $ss, $size, $lw, $fid, $vs, $dp, $kp, $eh, $ds)
                            """,
                            ("$op", plan.Id.ToDb()), ("$seq", i.Seq), ("$item", i.ItemId?.ToDb()), ("$loc", i.LocationId?.ToDb()),
                            ("$name", i.DisplayName), ("$a", (int)i.Action), ("$issue", (int)i.Issue), ("$ren", i.Renamed ? 1 : 0),
                            ("$sp", i.SourcePath), ("$ss", i.SourceSourceId?.ToDb()), ("$size", i.SourceSize), ("$lw", i.SourceWriteUtc?.ToDb()),
                            ("$fid", i.SourceFileId), ("$vs", i.SourceVolumeSerial), ("$dp", i.DestinationPath), ("$kp", i.KeepPath), ("$eh", i.ExpectedHash),
                            ("$ds", i.DestinationSourceId?.ToDb()));
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<FileOperationRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, $"SELECT {OperationColumns} FROM FileOperations o WHERE o.id = $id", ("$id", id.ToDb()));
                using var r = command.ExecuteReader();
                return r.Read() ? WithCounts(c, ReadOperation(r)) : null;
            },
            cancellationToken);

    public Task<IReadOnlyList<FileOperationRecord>> ListAsync(int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<FileOperationRecord>>(
            c =>
            {
                var list = new List<FileOperationRecord>();
                using (var command = c.Command(null, $"SELECT {OperationColumns} FROM FileOperations o WHERE o.state <> 3 ORDER BY o.created_utc DESC, o.id DESC LIMIT $n",
                    ("$n", Math.Clamp(limit, 1, 1000))))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        list.Add(ReadOperation(r));
                    }
                }

                return list.Select(o => WithCounts(c, o)).ToList();
            },
            cancellationToken);

    public Task<IReadOnlyList<OperationItemRecord>> GetItemsAsync(Guid id, int afterSeq, int limit, bool unfinishedOnly = false, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<OperationItemRecord>>(
            c =>
            {
                var list = new List<OperationItemRecord>();
                using var command = c.Command(null, $"""
                    SELECT {ItemColumns} FROM FileOperationItems
                    WHERE operation_id = $id AND seq > $after AND ($all = 1 OR outcome = 0)
                    ORDER BY seq LIMIT $n
                    """, ("$id", id.ToDb()), ("$after", afterSeq), ("$all", unfinishedOnly ? 0 : 1), ("$n", Math.Clamp(limit, 1, 5000)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(ReadItem(r));
                }

                return list;
            },
            cancellationToken);

    public Task<bool> ApproveAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "UPDATE FileOperations SET state = 1, approved_utc = $t WHERE id = $id AND state = 0",
            ("$t", _clock.UtcNow.ToDb()), ("$id", id.ToDb())) == 1, cancellationToken);

    public Task SetJobAsync(Guid id, Guid jobId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "UPDATE FileOperations SET job_id = $j WHERE id = $id", ("$j", jobId.ToDb()), ("$id", id.ToDb())), cancellationToken);

    public Task<bool> DiscardAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                // A preview, or (CHECK2-034) an approved operation that never started: no row has a step or an outcome, and no job is
                // waiting or running for it (approval, enqueue and recording the job are separate transactions).
                if (c.Execute(tx, """
                        UPDATE FileOperations SET state = 3, finished_utc = $t
                        WHERE id = $id AND (state = 0 OR (state = 1
                          AND NOT EXISTS (SELECT 1 FROM FileOperationItems WHERE operation_id = $id AND (step > 0 OR outcome <> 0))
                          AND NOT EXISTS (SELECT 1 FROM BackgroundJobs WHERE dedup_key = $dedup AND state IN (0, 1, 2, 6))))
                        """, ("$t", _clock.UtcNow.ToDb()), ("$id", id.ToDb()), ("$dedup", Application.FileOperations.FileOperationJobs.DedupKey(id))) != 1)
                {
                    return false;
                }

                c.Execute(tx, "DELETE FROM FileOperationItems WHERE operation_id = $id", ("$id", id.ToDb()));
                return true;
            },
            cancellationToken);

    public Task<bool> RequestRollbackAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => c.Execute(tx, "UPDATE FileOperations SET rollback_requested = 1 WHERE id = $id AND state = 1",
            ("$id", id.ToDb())) == 1, cancellationToken);

    // ------------------------------------------------------------------ journal steps

    public async Task<bool> AdvanceAsync(Guid id, int seq, OperationItemStep from, OperationItemStep toStep, string? contentHash = null, string? destinationFileId = null,
        CancellationToken cancellationToken = default) =>
        await AdvanceManyAsync(id, [new StepChange(seq, from, toStep, contentHash, destinationFileId)], cancellationToken).ConfigureAwait(false) == 1;

    public Task<int> AdvanceManyAsync(Guid id, IReadOnlyList<StepChange> changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Any(c => c.To == OperationItemStep.Done))
        {
            throw new ArgumentException("The final step is recorded with FinishItemAsync, together with its catalog change.", nameof(changes));
        }

        if (changes.Count == 0)
        {
            return Task.FromResult(0);
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                var moved = 0;
                foreach (var change in changes)
                {
                    var action = ActionOf(c, tx, id, change.Seq);
                    if (action is null || !OperationSteps.IsAllowed(action.Value, change.From, change.To))
                    {
                        throw new InvalidOperationException($"Step {change.From} → {change.To} is not allowed for a {action} row.");
                    }

                    moved += c.Execute(tx, """
                        UPDATE FileOperationItems SET step = $to,
                            content_hash = CASE WHEN $to = 0 THEN NULL ELSE coalesce($h, content_hash) END,
                            destination_file_id = CASE WHEN $to = 0 THEN NULL ELSE coalesce($f, destination_file_id) END
                        WHERE operation_id = $id AND seq = $seq AND step = $from AND outcome = 0
                        """,
                        ("$to", (int)change.To), ("$h", change.ContentHash), ("$f", change.DestinationFileId), ("$id", id.ToDb()), ("$seq", change.Seq),
                        ("$from", (int)change.From));
                }

                return moved;
            },
            cancellationToken);
    }

    public async Task<OperationItemOutcome?> FinishItemAsync(Guid id, int seq, OperationItemStep from, OperationItemOutcome outcome, OperationIssue issue, string? detail,
        CatalogReconciliation? catalog, CancellationToken cancellationToken = default) =>
        (await FinishManyAsync(id, [new RowFinish(seq, from, outcome, issue, detail, catalog)], cancellationToken).ConfigureAwait(false))[0];

    public Task<IReadOnlyList<OperationItemOutcome?>> FinishManyAsync(Guid id, IReadOnlyList<RowFinish> finishes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(finishes);
        if (finishes.Any(f => f.Outcome == OperationItemOutcome.None))
        {
            throw new ArgumentException("A final step needs an outcome.", nameof(finishes));
        }

        if (finishes.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<OperationItemOutcome?>>([]);
        }

        return _db.WriteAsync<IReadOnlyList<OperationItemOutcome?>>(
            (c, tx) =>
            {
                var results = new List<OperationItemOutcome?>(finishes.Count);
                foreach (var f in finishes)
                {
                    var current = c.Scalar<long?>(tx, "SELECT step FROM FileOperationItems WHERE operation_id = $id AND seq = $seq AND outcome = 0",
                        ("$id", id.ToDb()), ("$seq", f.Seq));
                    if (current is null || current.Value != (long)f.From)
                    {
                        results.Add(null); // already finished (a replay) or a lost race: nothing changes
                        continue;
                    }

                    var finalOutcome = f.Outcome;
                    var finalIssue = f.Issue;
                    var finalDetail = f.Detail;
                    if (f.Catalog is not null)
                    {
                        var conflict = Reconcile(c, tx, f.Catalog);
                        if (conflict is not null)
                        {
                            finalOutcome = OperationItemOutcome.Blocked;
                            finalIssue = OperationIssue.CatalogConflict;
                            finalDetail = Truncate((f.Detail is null ? string.Empty : f.Detail + " ") + conflict);
                            _logger.LogWarning("File operation {Operation} row {Seq}: catalog not changed ({Conflict})", id, f.Seq, conflict);
                        }
                    }

                    BeforeFinishCommit?.Invoke(id, f.Seq);
                    c.Execute(tx, """
                        UPDATE FileOperationItems SET step = 4, outcome = $o, issue = $i, detail = $d, finished_utc = $t
                        WHERE operation_id = $id AND seq = $seq AND step = $from AND outcome = 0
                        """,
                        ("$o", (int)finalOutcome), ("$i", (int)finalIssue), ("$d", Truncate(finalDetail)), ("$t", _clock.UtcNow.ToDb()),
                        ("$id", id.ToDb()), ("$seq", f.Seq), ("$from", (int)f.From));
                    results.Add(finalOutcome);
                }

                return results;
            },
            cancellationToken);
    }

    public Task<OperationCounts> CountAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => Count(c, null, id), cancellationToken);

    public Task<bool> FinishOperationAsync(Guid id, OperationCounts counts, bool rolledBack, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(counts);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var kind = c.Scalar<long?>(tx, "SELECT kind FROM FileOperations WHERE id = $id AND state = 1", ("$id", id.ToDb()));
                if (kind is null)
                {
                    return false;
                }

                c.Execute(tx, "UPDATE FileOperations SET state = 2, finished_utc = $t, summary_json = $s WHERE id = $id AND state = 1",
                    ("$t", _clock.UtcNow.ToDb()), ("$s", JsonSerializer.Serialize(counts)), ("$id", id.ToDb()));
                var result = rolledBack ? ActivityResult.Cancelled
                    : counts.IsCompleteSuccess ? ActivityResult.Succeeded
                    : counts.Succeeded > 0 || counts.SourceKept > 0 ? ActivityResult.Warning
                    : counts.Failed + counts.Blocked > 0 ? ActivityResult.Failed : ActivityResult.Info;
                var name = ((FileOperationKind)kind.Value).ToString(); // an argument the UI localizes (FileOp_Kind_*)
                // Recorded as a job activity: ActivityLog.category is CHECK-limited to 0-10 (schema 4) and is not rebuilt for this (ADR-143).
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Job, result,
                    rolledBack ? "fileop.rolledback" : "fileop.finished",
                    $"File operation ({name.ToLowerInvariant()}) {(rolledBack ? "rolled back" : "finished")}: {counts.Succeeded} done, {counts.Skipped} skipped, {counts.Failed} failed, " +
                    $"{counts.SourceKept} kept the original, {counts.Blocked} need review, {counts.RolledBack} rolled back, {counts.NotStarted} not started.")
                {
                    Arguments =
                    [
                        name, counts.Total.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        counts.Succeeded.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        counts.Skipped.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        counts.Failed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        counts.SourceKept.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        counts.Blocked.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        (counts.NotStarted + counts.RolledBack).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ],
                });
                return true;
            },
            cancellationToken);
    }

    // ------------------------------------------------------------------ catalog reconciliation (inside the final-step transaction)

    /// <summary>Applies the change, or returns why it cannot be applied without overriding the catalog (nothing is written then).</summary>
    private string? Reconcile(SqliteConnection c, SqliteTransaction tx, CatalogReconciliation change)
    {
        var now = _clock.UtcNow.ToDb();
        switch (change)
        {
            case MoveLocation m:
            {
                string? item = null, oldKey = null;
                using (var command = c.Command(tx, "SELECT item_id, path_key FROM FileLocations WHERE id = $id AND kind = 2", ("$id", m.LocationId.ToDb())))
                using (var r = command.ExecuteReader())
                {
                    if (r.Read())
                    {
                        item = r.GetString(0);
                        oldKey = r.GetString(1);
                    }
                }

                if (item is null)
                {
                    return null; // the location was removed from the catalog meanwhile; the file is where the journal says
                }

                if (!string.Equals(oldKey, PathKey.From(m.ExpectedOldPath), StringComparison.Ordinal))
                {
                    return "The catalogued path changed since the plan was made.";
                }

                var newKey = PathKey.From(m.NewPath);
                if (c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE kind = 2 AND path_key = $k AND id <> $id", ("$k", newKey), ("$id", m.LocationId.ToDb())) > 0)
                {
                    return "The new path is already catalogued for another entry.";
                }

                var scan = c.Scalar<long?>(tx, "SELECT scan_number FROM Sources WHERE id = $s", ("$s", m.NewSourceId.ToDb()));
                c.Execute(tx, """
                    UPDATE FileLocations SET source_id = $s, path = $p, path_key = $k, dir_key = $d, availability = 1, size_bytes = $size,
                        last_write_utc = $lw, last_seen_utc = $now, seen_scan = $scan, volume_serial = $vs, file_id = $fid,
                        content_hash = CASE WHEN $h IS NULL THEN content_hash ELSE $h END,
                        hashed_size = CASE WHEN $h IS NULL THEN hashed_size ELSE $size END,
                        hashed_write_utc = CASE WHEN $h IS NULL THEN hashed_write_utc ELSE $lw END,
                        hashed_utc = CASE WHEN $h IS NULL THEN hashed_utc ELSE $now END
                    WHERE id = $id
                    """,
                    ("$s", m.NewSourceId.ToDb()), ("$p", m.NewPath), ("$k", newKey), ("$d", CatalogWriter.DirectoryKey(m.NewPath)),
                    ("$size", m.Facts.SizeBytes), ("$lw", m.Facts.LastWriteUtc.ToDb()), ("$now", now), ("$scan", scan),
                    ("$vs", m.Facts.VolumeSerial), ("$fid", m.Facts.FileId), ("$h", m.Facts.ContentHash), ("$id", m.LocationId.ToDb()));
                if (m.FollowFileName)
                {
                    FollowFileName(c, tx, item, Path.GetFileName(m.ExpectedOldPath), Path.GetFileName(m.NewPath), now);
                }

                SearchIndexWriter.Reindex(c, tx, item.ToGuid(), _clock);
                CatalogWriter.RefreshDerivedState(c, tx, item.ToGuid());
                return null;
            }

            case AddLocation a:
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM LibraryItems WHERE id = $id", ("$id", a.ItemId.ToDb())) == 0)
                {
                    return null; // the item was deleted meanwhile; the copy stays on disk and the next scan catalogues it
                }

                Guid location;
                try
                {
                    location = CatalogWriter.InsertLocation(c, tx, _clock, a.ItemId, new NewReferencedLocation(a.Path, a.Facts.SizeBytes)
                    {
                        SourceId = a.SourceId,
                        LastWriteUtc = a.Facts.LastWriteUtc,
                        FileId = a.Facts.FileId,
                        VolumeSerial = a.Facts.VolumeSerial,
                    }, c.Scalar<long?>(tx, "SELECT scan_number FROM Sources WHERE id = $s", ("$s", a.SourceId.ToDb())));
                }
                catch (CatalogException)
                {
                    return "The new path is already catalogued for another entry.";
                }

                c.Execute(tx, "UPDATE FileLocations SET content_hash = $h, hashed_size = size_bytes, hashed_write_utc = last_write_utc, hashed_utc = $now WHERE id = $id",
                    ("$h", a.Facts.ContentHash), ("$now", now), ("$id", location.ToDb()));
                SearchIndexWriter.Reindex(c, tx, a.ItemId, _clock);
                CatalogWriter.RefreshDerivedState(c, tx, a.ItemId);
                return null;
            }

            case RecycledLocation d:
            {
                var item = c.Scalar<string>(tx, "SELECT item_id FROM FileLocations WHERE id = $id AND kind = 2", ("$id", d.LocationId.ToDb()));
                if (item is null)
                {
                    return null;
                }

                c.Execute(tx, "UPDATE FileLocations SET availability = 5, last_seen_utc = $now WHERE id = $id", ("$now", now), ("$id", d.LocationId.ToDb()));
                // An item whose only remaining copy went to the Recycle Bin moves to ArchiveX Trash (restorable; its metadata is kept).
                var others = c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE item_id = $i AND id <> $id AND availability IN (0, 1, 3, 4)",
                    ("$i", item), ("$id", d.LocationId.ToDb()));
                if (others == 0 && c.Execute(tx, "UPDATE LibraryItems SET trashed_utc = $now, modified_utc = $now WHERE id = $i AND trashed_utc IS NULL",
                        ("$now", now), ("$i", item)) == 1)
                {
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Metadata, ActivityResult.Succeeded, "item.trashed",
                        "Item moved to ArchiveX trash: its only copy was sent to the Recycle Bin")
                    {
                        ItemId = item.ToGuid(),
                    });
                }

                CatalogWriter.RefreshDerivedState(c, tx, item.ToGuid());
                return null;
            }

            default:
                throw new ArgumentException($"Unknown catalog change {change.GetType().Name}.", nameof(change));
        }
    }

    /// <summary>
    /// Phase 20: the display name follows a renamed file only while it still equals the old file name exactly (it was never edited);
    /// the extension column follows the name as it does when an item is added.
    /// </summary>
    private static void FollowFileName(SqliteConnection c, SqliteTransaction tx, string item, string oldName, string newName, long now)
    {
        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return;
        }

        var name = CatalogWriter.NormalizeDisplayName(newName);
        c.Execute(tx, """
            UPDATE LibraryItems SET display_name = $n, sort_name = $s, extension = $e, modified_utc = $now
            WHERE id = $id AND display_name = $old
            """,
            ("$n", name), ("$s", CatalogWriter.SortKey(name)), ("$e", LibraryItem.ExtensionOf(name)), ("$now", now), ("$id", item), ("$old", oldName));
    }

    // ------------------------------------------------------------------ Phase 20 reads

    public Task<IReadOnlyList<FolderEntry>> ListFolderEntriesAsync(IReadOnlyCollection<(Guid SourceId, string Folder)> folders, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folders);
        return _db.ReadAsync<IReadOnlyList<FolderEntry>>(
            c =>
            {
                var list = new List<FolderEntry>();
                foreach (var (source, folder) in folders)
                {
                    using var command = c.Command(null, """
                        SELECT l.item_id, l.id, l.path FROM FileLocations l
                        WHERE l.kind = 2 AND l.excluded_by IS NULL AND l.source_id = $s AND l.dir_key = $d
                        """, ("$s", source.ToDb()), ("$d", PathKey.From(folder)));
                    using var r = command.ExecuteReader();
                    while (r.Read())
                    {
                        list.Add(new FolderEntry(r.GetString(0).ToGuid(), r.GetString(1).ToGuid(), r.GetString(2)));
                    }
                }

                return list;
            },
            cancellationToken);
    }

    public Task<IReadOnlyDictionary<Guid, RenameMediaFacts>> LoadRenameFactsAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var ids = JsonSerializer.Serialize(itemIds.Select(i => i.ToDb()));
        return _db.ReadAsync<IReadOnlyDictionary<Guid, RenameMediaFacts>>(
            c =>
            {
                var result = new Dictionary<Guid, RenameMediaFacts>();
                using var command = c.Command(null, """
                    SELECT item_id, taken_local, width, height FROM MediaInfo
                    WHERE state = 0 AND item_id IN (SELECT value FROM json_each($ids))
                    """, ("$ids", ids));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    // taken_local is wall-clock time stored as milliseconds with a zero offset (SqliteMediaCatalog.WallClockMs).
                    var taken = r.GetNullableInt64(1) is { } ms
                        ? DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeMilliseconds(ms).DateTime, DateTimeKind.Unspecified)
                        : (DateTime?)null;
                    result[r.GetString(0).ToGuid()] = new RenameMediaFacts(taken, (int?)r.GetNullableInt64(2), (int?)r.GetNullableInt64(3));
                }

                return result;
            },
            cancellationToken);
    }

    public Task<IReadOnlyDictionary<Guid, string>> GetLocationPathsAsync(IReadOnlyCollection<Guid> locationIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(locationIds);
        var ids = JsonSerializer.Serialize(locationIds.Select(i => i.ToDb()));
        return _db.ReadAsync<IReadOnlyDictionary<Guid, string>>(
            c =>
            {
                var result = new Dictionary<Guid, string>();
                using var command = c.Command(null, "SELECT id, path FROM FileLocations WHERE kind = 2 AND id IN (SELECT value FROM json_each($ids))", ("$ids", ids));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    result[r.GetString(0).ToGuid()] = r.GetString(1);
                }

                return result;
            },
            cancellationToken);
    }

    public Task DiscardPlannedReversalAsync(Guid operationId, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var planned = c.Scalar<string>(tx, "SELECT id FROM FileOperations WHERE reverses_operation_id = $id AND state = 0", ("$id", operationId.ToDb()));
                if (planned is not null)
                {
                    c.Execute(tx, "UPDATE FileOperations SET state = 3, finished_utc = $t WHERE id = $p AND state = 0", ("$t", _clock.UtcNow.ToDb()), ("$p", planned));
                    c.Execute(tx, "DELETE FROM FileOperationItems WHERE operation_id = $p", ("$p", planned));
                }
            },
            cancellationToken);

    // ------------------------------------------------------------------ helpers

    private static FileOperationRecord WithCounts(SqliteConnection c, FileOperationRecord o)
    {
        int reversible, irreversible;
        using (var command = c.Command(null, ReversalCounts, ("$k", (int)o.Kind), ("$id", o.Id.ToDb())))
        using (var r = command.ExecuteReader())
        {
            r.Read();
            reversible = r.GetInt32(0);
            irreversible = r.GetInt32(1);
        }

        return o with { Counts = Count(c, null, o.Id), ReversibleRows = reversible, IrreversibleRows = irreversible };
    }

    private static OperationItemAction? ActionOf(SqliteConnection c, SqliteTransaction tx, Guid id, int seq) =>
        c.Scalar<long?>(tx, "SELECT action FROM FileOperationItems WHERE operation_id = $id AND seq = $seq", ("$id", id.ToDb()), ("$seq", seq)) is { } a
            ? (OperationItemAction)a : null;

    private static OperationCounts Count(SqliteConnection c, SqliteTransaction? tx, Guid id)
    {
        int total = 0, succeeded = 0, skipped = 0, failed = 0, notStarted = 0, rolledBack = 0, kept = 0, blocked = 0, unfinished = 0, warnings = 0;
        using var command = c.Command(tx, "SELECT outcome, issue <> 0, count(*) FROM FileOperationItems WHERE operation_id = $id GROUP BY outcome, issue <> 0", ("$id", id.ToDb()));
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            var n = r.GetInt32(2);
            total += n;
            switch ((OperationItemOutcome)r.GetInt32(0))
            {
                case OperationItemOutcome.None: unfinished += n; break;
                case OperationItemOutcome.Succeeded:
                    succeeded += n;
                    // RA-06: a succeeded row with an issue (the original was not found in the Recycle Bin) is a warning, not a plain success.
                    warnings += r.GetInt32(1) != 0 ? n : 0;
                    break;
                case OperationItemOutcome.Skipped: skipped += n; break;
                case OperationItemOutcome.Failed: failed += n; break;
                case OperationItemOutcome.NotStarted: notStarted += n; break;
                case OperationItemOutcome.RolledBack: rolledBack += n; break;
                case OperationItemOutcome.SourceKept: kept += n; break;
                case OperationItemOutcome.Blocked: blocked += n; break;
            }
        }

        return new OperationCounts(total, succeeded, skipped, failed, notStarted, rolledBack, kept, blocked, unfinished) { Warnings = warnings };
    }

    private static FileOperationRecord ReadOperation(SqliteDataReader r) => new()
    {
        Id = r.GetString(0).ToGuid(),
        Kind = (FileOperationKind)r.GetInt32(1),
        State = (FileOperationState)r.GetInt32(2),
        Policy = (ConflictPolicy)r.GetInt32(3),
        Destination = r.GetNullableString(4),
        DestinationSourceId = r.GetNullableString(5)?.ToGuid(),
        ItemCount = r.GetInt32(6),
        BytesPlanned = r.GetInt64(7),
        CreatedUtc = r.GetInt64(8).ToTime(),
        ApprovedUtc = r.GetNullableInt64(9)?.ToTime(),
        FinishedUtc = r.GetNullableInt64(10)?.ToTime(),
        JobId = r.GetNullableString(11)?.ToGuid(),
        RollbackRequested = r.GetInt64(12) != 0,
        ReversesOperationId = r.GetNullableString(13)?.ToGuid(),
        ReversesKind = r.GetNullableInt64(14) is { } rk ? (FileOperationKind)rk : null,
        ReversedById = r.GetNullableString(15)?.ToGuid(),
        ReversedByState = r.GetNullableInt64(16) is { } rs ? (FileOperationState)rs : null,
    };

    private static OperationItemRecord ReadItem(SqliteDataReader r) => new()
    {
        Seq = r.GetInt32(1),
        ItemId = r.GetNullableString(2)?.ToGuid(),
        LocationId = r.GetNullableString(3)?.ToGuid(),
        DisplayName = r.GetString(4),
        Action = (OperationItemAction)r.GetInt32(5),
        Issue = (OperationIssue)r.GetInt32(6),
        Renamed = r.GetInt64(7) != 0,
        SourcePath = r.GetNullableString(8),
        SourceSourceId = r.GetNullableString(9)?.ToGuid(),
        SourceSize = r.GetNullableInt64(10),
        SourceWriteUtc = r.GetNullableInt64(11)?.ToTime(),
        SourceFileId = r.GetNullableString(12),
        SourceVolumeSerial = r.GetNullableInt64(13),
        DestinationPath = r.GetNullableString(14),
        KeepPath = r.GetNullableString(15),
        ExpectedHash = r.GetNullableString(16),
        Step = (OperationItemStep)r.GetInt32(17),
        ContentHash = r.GetNullableString(18),
        DestinationFileId = r.GetNullableString(19),
        Outcome = (OperationItemOutcome)r.GetInt32(20),
        OutcomeIssue = (OperationIssue)r.GetInt32(21),
        Detail = r.GetNullableString(22),
        FinishedUtc = r.GetNullableInt64(23)?.ToTime(),
        DestinationSourceId = r.GetNullableString(24)?.ToGuid(),
    };

    private static string? Truncate(string? text) => text is null ? null : text.Length <= 1000 ? text : text[..1000];
}
