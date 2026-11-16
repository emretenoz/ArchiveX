using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Jobs;

/// <summary>
/// <c>BackgroundJobs</c> / <c>JobErrors</c>. Every state change is a single conditional UPDATE
/// (<c>WHERE id = $id AND state = $from</c>) inside a short IMMEDIATE transaction, so concurrent requests cannot
/// overwrite each other and no transaction is ever held open during file work.
/// </summary>
public sealed class SqliteJobStore : IJobStore
{
    private const string Columns = """
        id, job_type, state, priority, resource_class, dedup_key, subject, payload_json, checkpoint_json, result_json,
        state_reason, error, items_done, items_total, bytes_done, bytes_total, attempt, max_attempts, next_attempt_utc,
        pause_requested, cancel_requested, created_utc, started_utc, finished_utc, updated_utc, acknowledged_utc
        """;

    private const string ActiveStates = "(0, 1, 2, 6)";

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteJobStore(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<JobEnqueueResult> EnqueueAsync(NewJobRecord job, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        var request = job.Request;
        return _db.WriteAsync(
            (c, tx) =>
            {
                if (request.DedupKey is { } key && FindActive(c, tx, key) is { } existing)
                {
                    return new JobEnqueueResult(existing, false);
                }

                var id = Guid.CreateVersion7();
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    INSERT INTO BackgroundJobs (id, job_type, state, payload_json, priority, resource_class, dedup_key, subject,
                                                max_attempts, created_utc, updated_utc)
                    VALUES ($id, $type, 0, $payload, $priority, $class, $key, $subject, $max, $now, $now)
                    """,
                    ("$id", id.ToDb()), ("$type", request.Kind.ToString()), ("$payload", request.PayloadJson),
                    ("$priority", (int)request.Priority), ("$class", (int)job.ResourceClass), ("$key", request.DedupKey),
                    ("$subject", request.Subject), ("$max", job.MaxAttempts), ("$now", now));
                return new JobEnqueueResult(Get(c, tx, id)!, true);
            },
            cancellationToken);
    }

    public Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => Get(c, null, id), cancellationToken);

    public Task<IReadOnlyList<JobRecord>> ListAsync(JobListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var mask = query.States.Count == 0 ? 0x7F : query.States.Aggregate(0, (m, s) => m | (1 << (int)s));
        var limit = Math.Clamp(query.Limit, 1, 1000);
        return _db.ReadAsync<IReadOnlyList<JobRecord>>(
            c => Read(c, null, $"""
                SELECT {Columns} FROM BackgroundJobs
                WHERE (($mask >> state) & 1) = 1
                  AND ($kind IS NULL OR job_type = $kind)
                  AND ($noAck = 0 OR acknowledged_utc IS NULL)
                ORDER BY (state IN {ActiveStates}) DESC, coalesce(updated_utc, created_utc) DESC, id DESC
                LIMIT $limit
                """,
                ("$mask", mask), ("$kind", query.Kind?.ToString()), ("$noAck", query.ExcludeAcknowledged ? 1 : 0), ("$limit", limit)),
            cancellationToken);
    }

    public Task<JobCounts> CountAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var counts = new int[7];
                using var command = c.Command(null, """
                    SELECT state, count(*) FROM BackgroundJobs
                    WHERE state <> 4 OR acknowledged_utc IS NULL
                    GROUP BY state
                    """);
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    var state = r.GetInt32(0);
                    if (state is >= 0 and < 7)
                    {
                        counts[state] = r.GetInt32(1);
                    }
                }

                return new JobCounts(counts[0], counts[1], counts[2], counts[6], counts[4], counts[3], counts[5]);
            },
            cancellationToken);

    public Task<IReadOnlyList<JobRecord>> GetRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<JobRecord>>(
            c => Read(c, null, $"""
                SELECT {Columns} FROM BackgroundJobs
                WHERE state = 0 AND (next_attempt_utc IS NULL OR next_attempt_utc <= $now)
                ORDER BY priority DESC, created_utc, id
                LIMIT $limit
                """,
                ("$now", now.ToDb()), ("$limit", Math.Clamp(limit, 1, 1000))),
            cancellationToken);

    public Task<DateTimeOffset?> GetNextRetryAsync(DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c => c.Scalar<long?>(null, "SELECT min(next_attempt_utc) FROM BackgroundJobs WHERE state = 0 AND next_attempt_utc > $now", ("$now", now.ToDb())) is { } t
                ? t.ToTime()
                : (DateTimeOffset?)null,
            cancellationToken);

    public Task<JobRecord?> TryClaimAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) =>
            {
                var t = now.ToDb();
                var changed = c.Execute(tx, """
                    UPDATE BackgroundJobs
                    SET state = 1, attempt = attempt + 1, started_utc = coalesce(started_utc, $now), updated_utc = $now,
                        next_attempt_utc = NULL, finished_utc = NULL
                    WHERE id = $id AND state = 0 AND (next_attempt_utc IS NULL OR next_attempt_utc <= $now)
                    """,
                    ("$id", id.ToDb()), ("$now", t));
                return changed == 1 ? Get(c, tx, id) : null;
            },
            cancellationToken);

    public Task<bool> TransitionAsync(Guid id, JobTransition transition, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (!JobTransitions.IsAllowed(transition.From, transition.To))
        {
            throw new ArgumentException($"A job cannot change from {transition.From} to {transition.To}.", nameof(transition));
        }

        return _db.WriteAsync((c, tx) => Apply(c, tx, id, transition) == 1, cancellationToken);
    }

    public Task<bool> SaveProgressAsync(Guid id, JobProgress progress, string? checkpointJson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE BackgroundJobs
                SET items_done = $idone, items_total = $itotal, bytes_done = $bdone, bytes_total = $btotal, progress = $fraction,
                    checkpoint_json = coalesce($cp, checkpoint_json), updated_utc = $now
                WHERE id = $id AND state = 1
                """,
                ("$idone", Math.Max(0, progress.ItemsDone)), ("$itotal", progress.ItemsTotal), ("$bdone", Math.Max(0, progress.BytesDone)),
                ("$btotal", progress.BytesTotal), ("$fraction", Fraction(progress)), ("$cp", checkpointJson),
                ("$now", _clock.UtcNow.ToDb()), ("$id", id.ToDb())) == 1,
            cancellationToken);
    }

    public Task SetRequestFlagsAsync(Guid id, bool? pauseRequested, bool? cancelRequested, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE BackgroundJobs
                SET pause_requested = coalesce($p, pause_requested), cancel_requested = coalesce($c, cancel_requested), updated_utc = $now
                WHERE id = $id AND state IN (0, 1, 2, 6)
                """,
                ("$p", pauseRequested is null ? null : pauseRequested.Value ? 1 : 0),
                ("$c", cancelRequested is null ? null : cancelRequested.Value ? 1 : 0),
                ("$now", _clock.UtcNow.ToDb()), ("$id", id.ToDb())),
            cancellationToken);

    public Task RecordErrorAsync(Guid id, int attempt, JobErrorSeverity severity, string code, string message, string? target, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        return _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                INSERT INTO JobErrors (job_id, attempt, occurred_utc, severity, code, message, target)
                VALUES ($job, $attempt, $now, $severity, $code, $message, $target)
                """,
                ("$job", id.ToDb()), ("$attempt", Math.Max(0, attempt)), ("$now", _clock.UtcNow.ToDb()), ("$severity", (int)severity),
                ("$code", Truncate(code, 200)), ("$message", Truncate(message ?? string.Empty, 2000)), ("$target", target is null ? null : Truncate(target, 1000))),
            cancellationToken);
    }

    public Task<IReadOnlyList<JobErrorRecord>> GetErrorsAsync(Guid id, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<JobErrorRecord>>(
            c =>
            {
                var list = new List<JobErrorRecord>();
                using var command = c.Command(null, """
                    SELECT id, job_id, attempt, occurred_utc, severity, code, message, target
                    FROM JobErrors WHERE job_id = $job ORDER BY id DESC LIMIT $limit
                    """, ("$job", id.ToDb()), ("$limit", Math.Clamp(limit, 1, 1000)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new JobErrorRecord(r.GetInt64(0), r.GetString(1).ToGuid(), r.GetInt32(2), r.GetInt64(3).ToTime(),
                        (JobErrorSeverity)r.GetInt32(4), r.GetString(5), r.GetString(6), r.GetNullableString(7)));
                }

                return list;
            },
            cancellationToken);

    public Task<bool> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE BackgroundJobs SET acknowledged_utc = $now, updated_utc = $now
                WHERE id = $id AND state IN (3, 4, 5) AND acknowledged_utc IS NULL
                """,
                ("$now", _clock.UtcNow.ToDb()), ("$id", id.ToDb())) == 1,
            cancellationToken);

    public Task<IReadOnlyList<JobRecord>> ReconcileAfterRestartAsync(string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return _db.WriteAsync<IReadOnlyList<JobRecord>>(
            (c, tx) =>
            {
                var stale = Read(c, tx, $"SELECT {Columns} FROM BackgroundJobs WHERE state = 1 ORDER BY created_utc, id");
                var changed = new List<JobRecord>(stale.Count);
                foreach (var job in stale)
                {
                    var (to, why) = job.CancelRequested ? (JobState.Cancelled, "Cancelled (the request was made before ArchiveX stopped).")
                        : job.PauseRequested ? (JobState.Paused, "Paused (the request was made before ArchiveX stopped).")
                        : (JobState.Interrupted, reason);
                    if (Apply(c, tx, job.Id, new JobTransition(JobState.Running, to) { Reason = why }) == 1)
                    {
                        changed.Add(Get(c, tx, job.Id)!);
                    }
                }

                return changed;
            },
            cancellationToken);
    }

    public Task<int> PruneCompletedAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => c.Execute(tx, "DELETE FROM BackgroundJobs WHERE state = 3 AND finished_utc < $t", ("$t", olderThan.ToDb())),
            cancellationToken);

    private int Apply(SqliteConnection c, SqliteTransaction tx, Guid id, JobTransition t)
    {
        var now = _clock.UtcNow.ToDb();
        var p = t.Progress;
        var clearError = t.To == JobState.Completed || t.ResetAttempts;
        return c.Execute(tx, """
            UPDATE BackgroundJobs SET
                state = $to,
                state_reason = $reason,
                updated_utc = $now,
                error = CASE WHEN $clearError = 1 THEN NULL WHEN $error IS NOT NULL THEN $error ELSE error END,
                result_json = coalesce($result, result_json),
                next_attempt_utc = $next,
                finished_utc = CASE WHEN $to IN (3, 4, 5) THEN $now ELSE NULL END,
                attempt = CASE WHEN $reset = 1 THEN 0 ELSE attempt END,
                checkpoint_json = CASE WHEN $clearCp = 1 THEN NULL ELSE checkpoint_json END,
                items_done = CASE WHEN $hasP = 1 THEN $idone ELSE items_done END,
                items_total = CASE WHEN $hasP = 1 THEN $itotal ELSE items_total END,
                bytes_done = CASE WHEN $hasP = 1 THEN $bdone ELSE bytes_done END,
                bytes_total = CASE WHEN $hasP = 1 THEN $btotal ELSE bytes_total END,
                progress = CASE WHEN $to = 3 THEN 1 WHEN $hasP = 1 THEN $fraction ELSE progress END,
                pause_requested = CASE WHEN $to IN (0, 2) THEN 0 ELSE pause_requested END,
                cancel_requested = CASE WHEN $to = 0 THEN 0 ELSE cancel_requested END,
                acknowledged_utc = CASE WHEN $to = 0 THEN NULL ELSE acknowledged_utc END
            WHERE id = $id AND state = $from
            """,
            ("$to", (int)t.To), ("$from", (int)t.From), ("$reason", t.Reason), ("$now", now), ("$clearError", clearError ? 1 : 0),
            ("$error", t.Error is null ? null : Truncate(t.Error, 2000)), ("$result", t.ResultJson), ("$next", t.NextAttemptUtc?.ToDb()),
            ("$reset", t.ResetAttempts ? 1 : 0), ("$clearCp", t.ClearCheckpoint ? 1 : 0), ("$hasP", p is null ? 0 : 1),
            ("$idone", p is null ? 0 : Math.Max(0, p.ItemsDone)), ("$itotal", p?.ItemsTotal), ("$bdone", p is null ? 0 : Math.Max(0, p.BytesDone)),
            ("$btotal", p?.BytesTotal), ("$fraction", p is null ? 0 : Fraction(p)), ("$id", id.ToDb()));
    }

    private static double Fraction(JobProgress p) =>
        p.ItemsTotal is > 0 ? Math.Clamp((double)p.ItemsDone / p.ItemsTotal.Value, 0, 1)
        : p.BytesTotal is > 0 ? Math.Clamp((double)p.BytesDone / p.BytesTotal.Value, 0, 1)
        : 0;

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static JobRecord? FindActive(SqliteConnection c, SqliteTransaction tx, string key) =>
        Read(c, tx, $"SELECT {Columns} FROM BackgroundJobs WHERE dedup_key = $key AND state IN {ActiveStates} LIMIT 1", ("$key", key)).FirstOrDefault();

    private static JobRecord? Get(SqliteConnection c, SqliteTransaction? tx, Guid id) =>
        Read(c, tx, $"SELECT {Columns} FROM BackgroundJobs WHERE id = $id", ("$id", id.ToDb())).FirstOrDefault();

    private static List<JobRecord> Read(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] parameters)
    {
        var list = new List<JobRecord>();
        using var command = c.Command(tx, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            if (!Enum.TryParse<JobKind>(r.GetString(1), ignoreCase: false, out var kind) || !Enum.IsDefined(kind))
            {
                // A job written by a newer ArchiveX: never guessed at, never executed.
                continue;
            }

            list.Add(new JobRecord
            {
                Id = r.GetString(0).ToGuid(),
                Kind = kind,
                State = (JobState)r.GetInt32(2),
                Priority = (JobPriority)r.GetInt32(3),
                ResourceClass = (JobResourceClass)r.GetInt32(4),
                DedupKey = r.GetNullableString(5),
                Subject = r.GetNullableString(6),
                PayloadJson = r.GetNullableString(7),
                CheckpointJson = r.GetNullableString(8),
                ResultJson = r.GetNullableString(9),
                StateReason = r.GetNullableString(10),
                Error = r.GetNullableString(11),
                ItemsDone = r.GetInt64(12),
                ItemsTotal = r.GetNullableInt64(13),
                BytesDone = r.GetInt64(14),
                BytesTotal = r.GetNullableInt64(15),
                Attempt = r.GetInt32(16),
                MaxAttempts = r.GetInt32(17),
                NextAttemptUtc = r.GetNullableInt64(18)?.ToTime(),
                PauseRequested = r.GetInt64(19) == 1,
                CancelRequested = r.GetInt64(20) == 1,
                CreatedUtc = r.GetInt64(21).ToTime(),
                StartedUtc = r.GetNullableInt64(22)?.ToTime(),
                FinishedUtc = r.GetNullableInt64(23)?.ToTime(),
                UpdatedUtc = r.GetNullableInt64(24)?.ToTime(),
                AcknowledgedUtc = r.GetNullableInt64(25)?.ToTime(),
            });
        }

        return list;
    }
}
