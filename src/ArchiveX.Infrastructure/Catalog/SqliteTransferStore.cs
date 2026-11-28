using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Application.Sync;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>One file of a stored transfer.</summary>
public sealed record TransferFileRow(int Index, Guid? ItemId, string Name, long SizeBytes, string Sha256, string? LocalPath, long? LastWriteUtcMs,
    long DoneBytes, TransferFileState State, string? FinalPath, string? Error);

/// <summary>
/// The transfer journal (schema 10, ADR-126): one row per transfer and per file, written before and after every step, so a crash at any
/// point leaves a state that start-up recovery can finish or roll back — never an unverified file presented as received.
/// </summary>
public sealed class SqliteTransferStore
{
    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteTransferStore(SqliteExecutor db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    public Task CreateAsync(TransferRecord t, IReadOnlyList<TransferFileRow> files, CancellationToken ct) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                c.Execute(tx, """
                    INSERT INTO SyncTransfers (id, direction, peer_device, peer_label, state, plan_sha256, destination, file_count, total_bytes, protocol, created_utc, approved_utc)
                    VALUES ($id, $d, $p, $l, $s, $sha, $dest, $n, $b, $proto, $now, $ap)
                    """,
                    ("$id", t.Id.ToDb()), ("$d", t.Direction), ("$p", t.PeerDevice.ToDb()), ("$l", t.PeerLabel), ("$s", (int)t.State), ("$sha", t.PlanSha256),
                    ("$dest", t.Destination), ("$n", t.FileCount), ("$b", t.TotalBytes), ("$proto", LanProtocolVersions.Max), ("$now", _clock.UtcNow.ToDb()),
                    ("$ap", t.ApprovedUtc?.ToDb()));
                foreach (var f in files)
                {
                    c.Execute(tx, """
                        INSERT INTO SyncTransferFiles (transfer_id, idx, item_id, name, size_bytes, sha256, local_path, last_write_utc, done_bytes, state)
                        VALUES ($t, $i, $item, $n, $s, $h, $p, $w, 0, 0)
                        """,
                        ("$t", t.Id.ToDb()), ("$i", f.Index), ("$item", f.ItemId?.ToDb()), ("$n", f.Name), ("$s", f.SizeBytes), ("$h", f.Sha256),
                        ("$p", f.LocalPath), ("$w", f.LastWriteUtcMs));
                }
            },
            ct);

    private const string Columns = """
        t.id, t.direction, t.peer_device, t.peer_label, t.state, t.plan_sha256, t.destination, t.file_count, t.total_bytes, t.error, t.created_utc,
        t.approved_utc, t.finished_utc, (SELECT coalesce(sum(done_bytes), 0) FROM SyncTransferFiles f WHERE f.transfer_id = t.id)
        """;

    private static TransferRecord Read(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetString(0).ToGuid(), r.GetInt32(1), r.GetString(2).ToGuid(), r.GetString(3), (TransferState)r.GetInt32(4), r.GetString(5), r.GetNullableString(6),
        r.GetInt32(7), r.GetInt64(8), r.GetNullableString(9), r.GetInt64(10).ToTime(), r.GetNullableInt64(11)?.ToTime(), r.GetNullableInt64(12)?.ToTime(), r.GetInt64(13));

    public Task<(TransferRecord Transfer, IReadOnlyList<TransferFileRow> Files)?> GetAsync(Guid id, CancellationToken ct) =>
        _db.ReadAsync<(TransferRecord, IReadOnlyList<TransferFileRow>)?>(
            c =>
            {
                TransferRecord? t;
                using (var command = c.Command(null, $"SELECT {Columns} FROM SyncTransfers t WHERE t.id = $id", ("$id", id.ToDb())))
                using (var r = command.ExecuteReader())
                {
                    t = r.Read() ? Read(r) : null;
                }

                if (t is null)
                {
                    return null;
                }

                var files = new List<TransferFileRow>();
                using (var command = c.Command(null, """
                    SELECT idx, item_id, name, size_bytes, sha256, local_path, last_write_utc, done_bytes, state, final_path, error
                    FROM SyncTransferFiles WHERE transfer_id = $id ORDER BY idx
                    """, ("$id", id.ToDb())))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        files.Add(new TransferFileRow(r.GetInt32(0), r.GetNullableString(1)?.ToGuid(), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetNullableString(5),
                            r.GetNullableInt64(6), r.GetInt64(7), (TransferFileState)r.GetInt32(8), r.GetNullableString(9), r.GetNullableString(10)));
                    }
                }

                return (t, files);
            },
            ct);

    public Task<IReadOnlyList<TransferRecord>> ListAsync(int limit, CancellationToken ct) =>
        _db.ReadAsync<IReadOnlyList<TransferRecord>>(
            c =>
            {
                var list = new List<TransferRecord>();
                using var command = c.Command(null, $"SELECT {Columns} FROM SyncTransfers t ORDER BY t.created_utc DESC, t.id DESC LIMIT $l", ("$l", Math.Clamp(limit, 1, 500)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(Read(r));
                }

                return list;
            },
            ct);

    public Task SetStateAsync(Guid id, TransferState state, string? error, string? destination, bool approved, CancellationToken ct) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE SyncTransfers SET state = $s, error = $e, destination = coalesce($d, destination),
                    approved_utc = CASE WHEN $a = 1 THEN coalesce(approved_utc, $now) ELSE approved_utc END,
                    finished_utc = CASE WHEN $s IN (4, 5, 6) THEN $now ELSE NULL END
                WHERE id = $id
                """,
                ("$s", (int)state), ("$e", error is { Length: > 2000 } ? error[..2000] : error), ("$d", destination), ("$a", approved ? 1 : 0),
                ("$now", _clock.UtcNow.ToDb()), ("$id", id.ToDb())),
            ct);

    public Task SetFileAsync(Guid id, int index, TransferFileState state, long? doneBytes, string? finalPath, string? error, CancellationToken ct) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE SyncTransferFiles SET state = $s, done_bytes = coalesce($b, done_bytes), final_path = coalesce($f, final_path), error = $e
                WHERE transfer_id = $id AND idx = $i
                """,
                ("$s", (int)state), ("$b", doneBytes), ("$f", finalPath), ("$e", error is { Length: > 1000 } ? error[..1000] : error), ("$id", id.ToDb()), ("$i", index)),
            ct);

    /// <summary>
    /// Records a verified, finalized received file in the catalog and marks it registered, in one transaction. Idempotent: a path already
    /// catalogued is only marked. The copy belongs to the item the sender named when it exists here (for example a metadata-only entry
    /// imported earlier); otherwise a new item is created. The verified SHA-256 is recorded for this exact size and time.
    /// </summary>
    public Task RegisterAsync(Guid transferId, TransferFileRow file, string finalPath, DateTimeOffset lastWriteUtc, CancellationToken ct) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                if (c.Scalar<long>(tx, "SELECT count(*) FROM FileLocations WHERE kind = 2 AND path_key = $k", ("$k", PathKey.From(finalPath))) == 0)
                {
                    Guid? source = null;
                    using (var command = c.Command(tx, "SELECT id, root_path FROM Sources WHERE storage_state <> 7"))
                    using (var r = command.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            if (PathPolicy.IsWithin(r.GetString(1), finalPath, allowEqual: false))
                            {
                                source = r.GetString(0).ToGuid();
                                break;
                            }
                        }
                    }

                    var location = new NewReferencedLocation(finalPath, file.SizeBytes) { SourceId = source, LastWriteUtc = lastWriteUtc };
                    Guid itemId;
                    if (file.ItemId is { } existing && ItemRows.ItemExists(c, tx, existing) && ContentBelongsTo(c, tx, existing, transferId, file))
                    {
                        itemId = existing;
                        CatalogWriter.InsertLocation(c, tx, _clock, itemId, location);
                        CatalogWriter.RefreshDerivedState(c, tx, itemId);
                        c.Execute(tx, "DELETE FROM SyncForeignLocations WHERE item_id = $id", ("$id", itemId.ToDb()));
                        SearchIndexWriter.Reindex(c, tx, itemId, _clock);
                    }
                    else
                    {
                        itemId = CatalogWriter.AddItem(c, tx, _clock, new NewLibraryItem(file.Name, file.SizeBytes), location);
                    }

                    c.Execute(tx, """
                        UPDATE FileLocations SET content_hash = $h, hashed_size = size_bytes, hashed_write_utc = last_write_utc, hashed_utc = $now
                        WHERE kind = 2 AND path_key = $k
                        """, ("$h", file.Sha256), ("$now", _clock.UtcNow.ToDb()), ("$k", PathKey.From(finalPath)));
                }

                c.Execute(tx, "UPDATE SyncTransferFiles SET state = $s, final_path = $f, error = NULL WHERE transfer_id = $id AND idx = $i",
                    ("$s", (int)TransferFileState.Registered), ("$f", finalPath), ("$id", transferId.ToDb()), ("$i", file.Index));
            },
            ct);

    /// <summary>
    /// Check #2 (CHECK2-019): the item id in a transfer is the peer's claim. The received file joins that item only when its content is
    /// proven (a copy of the item has the same SHA-256) or, for an item known here only from metadata, when this same peer announced a
    /// location of it with the same size and no copy of it has different content. Otherwise the file becomes a new item, so a peer cannot
    /// attach arbitrary content to the user's tags, collections and description.
    /// </summary>
    private static bool ContentBelongsTo(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, Guid itemId, Guid transferId, TransferFileRow file)
    {
        if (c.Scalar<long>(tx, "SELECT EXISTS (SELECT 1 FROM FileLocations WHERE item_id = $i AND (content_hash = $h OR blob_hash = $h))",
                ("$i", itemId.ToDb()), ("$h", file.Sha256)) == 1)
        {
            return true;
        }

        var differs = c.Scalar<long>(tx, """
            SELECT EXISTS (SELECT 1 FROM FileLocations WHERE item_id = $i
                           AND ((content_hash IS NOT NULL AND content_hash <> $h) OR (blob_hash IS NOT NULL AND blob_hash <> $h)))
            """, ("$i", itemId.ToDb()), ("$h", file.Sha256)) == 1;
        return !differs && c.Scalar<long>(tx, """
            SELECT EXISTS (SELECT 1 FROM SyncForeignLocations f JOIN SyncTransfers t ON t.id = $t
                           WHERE f.item_id = $i AND f.origin = t.peer_device AND f.size_bytes = $size)
            """, ("$i", itemId.ToDb()), ("$t", transferId.ToDb()), ("$size", file.SizeBytes)) == 1;
    }

    /// <summary>Transfers left "transferring" by a crash become "interrupted" (resumable).</summary>
    public Task<int> MarkInterruptedAsync(CancellationToken ct) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, "UPDATE SyncTransfers SET state = 7, error = coalesce(error, 'ArchiveX closed during the transfer.') WHERE state IN (2, 3)"),
            ct);
}
