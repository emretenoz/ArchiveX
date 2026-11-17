using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Import recovery journal (<c>ImportJobs</c>). The final commit registers the blob, writes the catalog
/// rows and completes the job in one transaction, so a crash can never leave a "completed" job without
/// its item or an item without a completed job.
/// </summary>
public sealed class SqliteImportJournal : IImportJournal
{
    private const string Columns = "id, state, source_path, staging_path, expected_size, content_hash, item_id, error, created_utc, updated_utc, background_job_id";

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteImportJournal(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<Guid> StartAsync(string sourcePath, string stagingPath, long expectedSize, CancellationToken cancellationToken = default) =>
        StartAsync(sourcePath, stagingPath, expectedSize, null, cancellationToken);

    public Task<Guid> StartAsync(string sourcePath, string stagingPath, long expectedSize, Guid? backgroundJobId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingPath);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var id = Guid.CreateVersion7();
                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    INSERT INTO ImportJobs (id, state, source_path, staging_path, expected_size, created_utc, updated_utc, background_job_id)
                    VALUES ($id, $s, $src, $stg, $size, $now, $now, $bg)
                    """,
                    ("$id", id.ToDb()), ("$s", (int)JobState.Running), ("$src", sourcePath), ("$stg", stagingPath),
                    ("$size", expectedSize), ("$now", now), ("$bg", backgroundJobId?.ToDb()));
                return id;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<ImportJobRecord>> GetForBackgroundJobAsync(Guid backgroundJobId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<ImportJobRecord>>(
            c => Read(c, $"SELECT {Columns} FROM ImportJobs WHERE background_job_id = $bg ORDER BY created_utc, id", ("$bg", backgroundJobId.ToDb())),
            cancellationToken);

    public Task MarkVerifiedAsync(Guid jobId, ContentHash hash, CancellationToken cancellationToken = default) =>
        _db.WriteAsync(
            (c, tx) => RequireRunning(c.Execute(tx,
                "UPDATE ImportJobs SET content_hash = $h, bytes_done = coalesce(expected_size, 0), updated_utc = $now WHERE id = $id AND state = $running",
                ("$h", hash.Value), ("$now", _clock.UtcNow.ToDb()), ("$id", jobId.ToDb()), ("$running", (int)JobState.Running)), jobId),
            cancellationToken);

    public Task<LibraryItem> CommitAsync(Guid jobId, ImportCommit commit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        return _db.WriteAsync(
            (c, tx) =>
            {
                var state = c.Scalar<long?>(tx, "SELECT state FROM ImportJobs WHERE id = $id", ("$id", jobId.ToDb()));
                if (state != (long)JobState.Running)
                {
                    throw new InvalidOperationException($"Import job {jobId} is not running.");
                }

                CatalogWriter.RegisterBlob(c, tx, commit.Blob);

                Guid itemId;
                if (commit.AttachToItemId is { } existing)
                {
                    if (!ItemRows.ItemExists(c, tx, existing))
                    {
                        throw new CatalogNotFoundException($"Item {existing} does not exist.");
                    }

                    CatalogWriter.InsertLocation(c, tx, _clock, existing, new NewManagedLocation(commit.Blob.Hash));
                    c.Execute(tx, "UPDATE LibraryItems SET content_hash = coalesce(content_hash, $h), modified_utc = $now WHERE id = $id",
                        ("$h", commit.Blob.Hash.Value), ("$now", _clock.UtcNow.ToDb()), ("$id", existing.ToDb()));
                    CatalogWriter.RefreshDerivedState(c, tx, existing);
                    SearchIndexWriter.Reindex(c, tx, existing, _clock);
                    itemId = existing;
                }
                else
                {
                    itemId = CatalogWriter.AddItem(c, tx, _clock, commit.Item with { ContentHash = commit.Blob.Hash }, new NewManagedLocation(commit.Blob.Hash));
                }

                if (commit.OriginZone is { } zone and >= 1 and <= 4)
                {
                    // Mark-of-the-Web of the original (zone number only, never its URLs). The stricter zone wins when a
                    // further copy is attached to the item.
                    c.Execute(tx, """
                        INSERT INTO Metadata (item_id, key, value) VALUES ($item, $key, $zone)
                        ON CONFLICT (item_id, key) DO UPDATE SET value = CASE WHEN CAST(value AS INTEGER) >= CAST(excluded.value AS INTEGER) THEN value ELSE excluded.value END
                        """,
                        ("$item", itemId.ToDb()), ("$key", Application.Security.ZoneIdentifier.MetadataKey), ("$zone", zone.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }

                var now = _clock.UtcNow.ToDb();
                c.Execute(tx, """
                    UPDATE ImportJobs SET state = $done, item_id = $item, content_hash = $h, staging_path = NULL, error = NULL, updated_utc = $now
                    WHERE id = $id
                    """,
                    ("$done", (int)JobState.Completed), ("$item", itemId.ToDb()), ("$h", commit.Blob.Hash.Value), ("$now", now), ("$id", jobId.ToDb()));
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Import, ActivityResult.Succeeded, "import.completed",
                    "Imported into managed vault (original untouched): " + commit.Item.DisplayName)
                {
                    ItemId = itemId,
                    JobId = BackgroundJobOf(c, tx, jobId),
                    Arguments = [commit.Item.DisplayName],
                });
                return ItemRows.GetItem(c, tx, itemId)!;
            },
            cancellationToken);
    }

    public Task EndAsync(Guid jobId, JobState state, string reason, CancellationToken cancellationToken = default)
    {
        if (state is not (JobState.Failed or JobState.Cancelled or JobState.Interrupted))
        {
            throw new ArgumentOutOfRangeException(nameof(state), "Only Failed, Cancelled or Interrupted end a job this way.");
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                var now = _clock.UtcNow.ToDb();
                if (c.Execute(tx, "UPDATE ImportJobs SET state = $s, error = $e, updated_utc = $now WHERE id = $id AND state IN (0, 1)",
                    ("$s", (int)state), ("$e", reason), ("$now", now), ("$id", jobId.ToDb())) > 0)
                {
                    var source = c.Scalar<string>(tx, "SELECT source_path FROM ImportJobs WHERE id = $id", ("$id", jobId.ToDb())) ?? string.Empty;
                    var result = state switch
                    {
                        JobState.Failed => ActivityResult.Failed,
                        JobState.Cancelled => ActivityResult.Cancelled,
                        _ => ActivityResult.Warning,
                    };
                    ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Import, result, "import." + state.ToString().ToLowerInvariant(), reason)
                    {
                        JobId = BackgroundJobOf(c, tx, jobId),
                        Arguments = [Path.GetFileName(source), reason],
                    });
                }
            },
            cancellationToken);
    }

    private static Guid? BackgroundJobOf(SqliteConnection c, SqliteTransaction tx, Guid importJobId) =>
        c.Scalar<string>(tx, "SELECT background_job_id FROM ImportJobs WHERE id = $id", ("$id", importJobId.ToDb())) is { } bg ? bg.ToGuid() : null;

    public Task<IReadOnlyList<ImportJobRecord>> GetUnfinishedAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<ImportJobRecord>>(c => Read(c, $"SELECT {Columns} FROM ImportJobs WHERE state IN (0, 1) ORDER BY created_utc"), cancellationToken);

    public Task<IReadOnlyList<ImportJobRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.ReadAsync<IReadOnlyList<ImportJobRecord>>(c => Read(c, $"SELECT {Columns} FROM ImportJobs ORDER BY created_utc DESC, id DESC LIMIT $l", ("$l", limit)), cancellationToken);
    }

    private static List<ImportJobRecord> Read(SqliteConnection c, string sql, params (string, object?)[] parameters)
    {
        var list = new List<ImportJobRecord>();
        using var command = c.Command(null, sql, parameters);
        using var r = command.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ImportJobRecord(
                r.GetString(0).ToGuid(),
                (JobState)r.GetInt32(1),
                r.GetString(2),
                r.GetNullableString(3),
                r.GetNullableInt64(4),
                r.GetNullableString(5) is { } h ? ContentHash.Parse(h) : default,
                r.GetNullableString(6)?.ToGuid(),
                r.GetNullableString(7),
                r.GetInt64(8).ToTime(),
                r.GetInt64(9).ToTime())
            {
                BackgroundJobId = r.GetNullableString(10)?.ToGuid(),
            });
        }

        return list;
    }

    private static void RequireRunning(int changed, Guid jobId)
    {
        if (changed == 0)
        {
            throw new InvalidOperationException($"Import job {jobId} is not running.");
        }
    }
}
