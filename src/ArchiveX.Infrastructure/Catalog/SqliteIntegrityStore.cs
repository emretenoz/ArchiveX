using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Integrity;
using ArchiveX.Domain.Integrity;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteIntegrityStore : IIntegrityStore
{
    private const string BlobColumns = "hash, size_bytes, relative_path, stored_utc, last_verified_utc, verify_status, last_checked_utc, verify_detail";
    private const string RunColumns = "id, target_kind, target_id, result, started_utc, checked_utc, job_id, details";

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteIntegrityStore(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<IReadOnlyList<BlobRecord>> GetBlobsAsync(string? afterHash, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<BlobRecord>>(
            c => ReadBlobs(c, $"SELECT {BlobColumns} FROM ManagedBlobs WHERE ($after IS NULL OR hash > $after) ORDER BY hash LIMIT $limit",
                ("$after", afterHash), ("$limit", Math.Clamp(limit, 1, 5000))),
            cancellationToken);

    public Task<int> CountBlobsAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => (int)c.Scalar<long>(null, "SELECT count(*) FROM ManagedBlobs"), cancellationToken);

    public Task SaveBlobResultsAsync(IReadOnlyList<BlobCheckResult> results, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
        {
            return Task.CompletedTask;
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                foreach (var r in results)
                {
                    c.Execute(tx, """
                        UPDATE ManagedBlobs SET
                            verify_status = $status,
                            last_checked_utc = $t,
                            verify_detail = $detail,
                            last_verified_utc = CASE WHEN $status = 1 THEN $t ELSE last_verified_utc END
                        WHERE hash = $hash
                        """,
                        ("$status", (int)r.Status), ("$t", r.CheckedUtc.ToDb()), ("$detail", r.Detail is { Length: > 1000 } d ? d[..1000] : r.Detail),
                        ("$hash", r.Hash.Value));
                }
            },
            cancellationToken);
    }

    public Task<BlobHealthCounts> GetBlobCountsAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, """
                    SELECT count(*),
                           coalesce(sum(verify_status = 1), 0),
                           coalesce(sum(verify_status = 0), 0),
                           coalesce(sum(verify_status = 2), 0),
                           coalesce(sum(verify_status = 3), 0),
                           coalesce(sum(verify_status IN (4, 5)), 0),
                           coalesce(sum(verify_status = 6), 0),
                           coalesce(sum(size_bytes), 0)
                    FROM ManagedBlobs
                    """);
                using var r = command.ExecuteReader();
                r.Read();
                return new BlobHealthCounts(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt64(7));
            },
            cancellationToken);

    public Task<IReadOnlyList<BlobProblem>> GetBlobProblemsAsync(int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<BlobProblem>>(
            c =>
            {
                var blobs = ReadBlobs(c, $"SELECT {BlobColumns} FROM ManagedBlobs WHERE verify_status >= 2 ORDER BY last_checked_utc DESC, hash LIMIT $limit",
                    ("$limit", Math.Clamp(limit, 1, 1000)));
                var problems = new List<BlobProblem>(blobs.Count);
                foreach (var blob in blobs)
                {
                    var items = new List<AffectedItem>();
                    using (var command = c.Command(null, """
                        SELECT DISTINCT i.id, i.display_name FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                        WHERE l.kind = 1 AND l.blob_hash = $h
                        UNION
                        SELECT DISTINCT i.id, i.display_name FROM FileVersions v JOIN LibraryItems i ON i.id = v.item_id
                        WHERE v.blob_hash = $h
                        LIMIT 50
                        """, ("$h", blob.Hash.Value)))
                    using (var r = command.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            items.Add(new AffectedItem(r.GetString(0).ToGuid(), r.GetString(1), []));
                        }
                    }

                    for (var i = 0; i < items.Count; i++)
                    {
                        var copies = new List<string>();
                        using var command = c.Command(null,
                            "SELECT path FROM FileLocations WHERE item_id = $id AND kind = 2 ORDER BY availability = 1 DESC, path LIMIT 10",
                            ("$id", items[i].ItemId.ToDb()));
                        using var r = command.ExecuteReader();
                        while (r.Read())
                        {
                            copies.Add(r.GetString(0));
                        }

                        items[i] = items[i] with { ReferencedCopies = copies };
                    }

                    problems.Add(new BlobProblem(blob, items));
                }

                return problems;
            },
            cancellationToken);

    public Task<IReadOnlySet<string>> FindRegisteredAsync(IReadOnlyCollection<string> hashes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        return _db.ReadAsync<IReadOnlySet<string>>(
            c =>
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                using var command = c.Command(null, "SELECT 1 FROM ManagedBlobs WHERE hash = $h");
                var p = command.Parameters.Add("$h", SqliteType.Text);
                foreach (var hash in hashes)
                {
                    p.Value = hash;
                    if (command.ExecuteScalar() is not null)
                    {
                        found.Add(hash);
                    }
                }

                return found;
            },
            cancellationToken);
    }

    public Task<long> RecordRunAsync(NewIntegrityRun run, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(run.TargetKind);
        return _db.WriteAsync(
            (c, tx) =>
            {
                c.Execute(tx, """
                    INSERT INTO IntegrityChecks (target_kind, target_id, result, details, checked_utc, job_id, started_utc)
                    VALUES ($kind, $target, $result, $details, $t, $job, $started)
                    """,
                    ("$kind", run.TargetKind), ("$target", run.TargetId), ("$result", (int)run.Result), ("$details", run.DetailsJson),
                    ("$t", _clock.UtcNow.ToDb()), ("$job", run.JobId?.ToDb()), ("$started", run.StartedUtc?.ToDb()));
                return c.Scalar<long>(tx, "SELECT last_insert_rowid()");
            },
            cancellationToken);
    }

    public Task<IntegrityRun?> GetLatestRunAsync(string targetKind, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c => ReadRuns(c, $"SELECT {RunColumns} FROM IntegrityChecks WHERE target_kind = $k ORDER BY checked_utc DESC, id DESC LIMIT 1", ("$k", targetKind)).FirstOrDefault(),
            cancellationToken);

    public Task<IReadOnlyList<IntegrityRun>> GetRunsAsync(string? targetKind, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<IntegrityRun>>(
            c => ReadRuns(c, $"SELECT {RunColumns} FROM IntegrityChecks WHERE ($k IS NULL OR target_kind = $k) ORDER BY checked_utc DESC, id DESC LIMIT $l",
                ("$k", targetKind), ("$l", Math.Clamp(limit, 1, 500))),
            cancellationToken);

    private static List<BlobRecord> ReadBlobs(SqliteConnection c, string sql, params (string, object?)[] parameters)
    {
        var list = new List<BlobRecord>();
        using var command = c.Command(null, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            var status = (BlobVerificationStatus)r.GetInt32(5);
            list.Add(new BlobRecord(
                ContentHash.Parse(r.GetString(0)),
                r.GetInt64(1),
                r.GetString(2),
                r.GetInt64(3).ToTime(),
                r.GetNullableInt64(4)?.ToTime(),
                Enum.IsDefined(status) ? status : BlobVerificationStatus.NotVerified,
                r.GetNullableInt64(6)?.ToTime(),
                r.GetNullableString(7)));
        }

        return list;
    }

    private static List<IntegrityRun> ReadRuns(SqliteConnection c, string sql, params (string, object?)[] parameters)
    {
        var list = new List<IntegrityRun>();
        using var command = c.Command(null, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            var result = (HealthStatus)r.GetInt32(3);
            list.Add(new IntegrityRun(
                r.GetInt64(0),
                r.GetString(1),
                r.GetNullableString(2),
                Enum.IsDefined(result) ? result : HealthStatus.Unknown,
                r.GetNullableInt64(4)?.ToTime(),
                r.GetInt64(5).ToTime(),
                Guid.TryParseExact(r.GetNullableString(6), "D", out var job) ? job : null,
                r.GetNullableString(7)));
        }

        return list;
    }
}
