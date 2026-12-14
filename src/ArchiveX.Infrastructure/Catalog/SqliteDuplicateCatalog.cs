using ArchiveX.Application.Integrity;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Duplicate detection queries. Candidates are found by size (index <c>IX_FileLocations_RefSize</c>); duplicates are only
/// ever reported by equal SHA-256. A referenced hash counts only while the file still has the size and write time it was
/// hashed at. A managed blob is one physical copy no matter how many items reference it.
/// </summary>
public sealed class SqliteDuplicateCatalog : IDuplicateCatalog
{
    // Referenced location of a non-trashed item that may still exist (unknown, available or offline).
    private const string LiveReferenced = "l.kind = 2 AND l.excluded_by IS NULL AND l.availability IN (0, 1, 3) AND i.trashed_utc IS NULL";

    private const string FreshHash = "l.content_hash IS NOT NULL AND l.hashed_size = l.size_bytes AND l.hashed_write_utc IS l.last_write_utc";

    private const string CandidateWhere = """
        l.kind = 2 AND l.excluded_by IS NULL AND l.size_bytes > 0 AND l.availability IN (0, 1) AND i.trashed_utc IS NULL
        AND (l.content_hash IS NULL OR l.hashed_size IS NOT l.size_bytes OR l.hashed_write_utc IS NOT l.last_write_utc)
        AND (
            EXISTS (SELECT 1 FROM FileLocations o JOIN LibraryItems oi ON oi.id = o.item_id
                    WHERE o.kind = 2 AND o.excluded_by IS NULL AND o.size_bytes = l.size_bytes AND o.id <> l.id AND o.availability IN (0, 1, 3) AND oi.trashed_utc IS NULL)
            OR EXISTS (SELECT 1 FROM ManagedBlobs b WHERE b.size_bytes = l.size_bytes))
        """;

    private const string GroupsCte = $"""
        WITH ref AS (
            SELECT l.content_hash AS h, max(l.size_bytes) AS sz, count(*) AS n
            FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
            WHERE {LiveReferenced} AND {FreshHash}
            GROUP BY l.content_hash
        ), g AS (
            SELECT r.h, r.sz, r.n,
                   CASE WHEN EXISTS (SELECT 1 FROM ManagedBlobs b WHERE b.hash = r.h
                                     AND EXISTS (SELECT 1 FROM FileLocations ml JOIN LibraryItems mi ON mi.id = ml.item_id
                                                 WHERE ml.kind = 1 AND ml.blob_hash = b.hash AND mi.trashed_utc IS NULL))
                        THEN 1 ELSE 0 END AS m
            FROM ref r
        ), groups AS (
            SELECT h, sz, n, m, (n + m - 1) * sz AS extra FROM g WHERE n + m >= 2
        )
        """;

    private readonly SqliteExecutor _db;

    public SqliteDuplicateCatalog(SqliteExecutor db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public Task<IReadOnlyList<HashCandidate>> GetHashCandidatesAsync(CandidateCursor? after, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<HashCandidate>>(
            c =>
            {
                var list = new List<HashCandidate>();
                // Walk IX_FileLocations_RefSize (size_bytes, id) from the cursor: the row-value comparison is a range
                // seek, and CROSS JOIN keeps FileLocations as the outer loop, so every page costs O(page), not O(table).
                using var command = c.Command(null, $"""
                    SELECT l.id, l.item_id, l.path, l.size_bytes, l.last_write_utc
                    FROM FileLocations l INDEXED BY IX_FileLocations_RefSize CROSS JOIN LibraryItems i
                    WHERE i.id = l.item_id AND {CandidateWhere}
                      AND (l.size_bytes, l.id) > ($size, $id)
                    ORDER BY l.size_bytes, l.id
                    LIMIT $limit
                    """,
                    ("$size", after?.SizeBytes ?? 0L), ("$id", after?.LocationId.ToDb() ?? string.Empty), ("$limit", Math.Clamp(limit, 1, 5000)));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new HashCandidate(r.GetString(0).ToGuid(), r.GetString(1).ToGuid(), r.GetString(2), r.GetInt64(3), r.GetNullableInt64(4)?.ToTime()));
                }

                return list;
            },
            cancellationToken);

    public Task<(long Count, long Bytes)> CountHashCandidatesAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, $"""
                    SELECT count(*), coalesce(sum(l.size_bytes), 0)
                    FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                    WHERE {CandidateWhere}
                    """);
                using var r = command.ExecuteReader();
                r.Read();
                return (r.GetInt64(0), r.GetInt64(1));
            },
            cancellationToken);

    public Task<int> SaveHashesAsync(IReadOnlyList<LocationHash> hashes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hashes);
        if (hashes.Count == 0)
        {
            return Task.FromResult(0);
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                var saved = 0;
                foreach (var h in hashes)
                {
                    var changed = c.Execute(tx, """
                        UPDATE FileLocations SET content_hash = $h, hashed_size = $size, hashed_write_utc = $lw, hashed_utc = $t
                        WHERE id = $id AND kind = 2 AND size_bytes = $size AND last_write_utc IS $lw
                        """,
                        ("$h", h.Hash.Value), ("$size", h.SizeBytes), ("$lw", h.LastWriteUtc?.ToDb()), ("$t", h.HashedUtc.ToDb()), ("$id", h.LocationId.ToDb()));
                    if (changed == 1)
                    {
                        saved++;

                        // The item's own hash (shown in the details pane) is filled only when this is its only copy.
                        c.Execute(tx, """
                            UPDATE LibraryItems SET content_hash = $h
                            WHERE id = (SELECT item_id FROM FileLocations WHERE id = $id)
                              AND content_hash IS NULL
                              AND (SELECT count(*) FROM FileLocations f WHERE f.item_id = LibraryItems.id) = 1
                            """,
                            ("$h", h.Hash.Value), ("$id", h.LocationId.ToDb()));
                    }
                }

                return saved;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<DuplicateGroup>> GetGroupsAsync(DuplicateCursor? after, int limit, CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyList<DuplicateGroup>>(
            c =>
            {
                var heads = new List<(string Hash, long Size, int Referenced, int Managed)>();
                using (var command = c.Command(null, $"""
                    {GroupsCte}
                    SELECT h, sz, n, m FROM groups
                    WHERE ($extra IS NULL OR extra < $extra OR (extra = $extra AND h > $hash))
                    ORDER BY extra DESC, h
                    LIMIT $limit
                    """,
                    ("$extra", after?.ExtraBytes), ("$hash", after?.Hash), ("$limit", Math.Clamp(limit, 1, 500))))
                using (var r = command.ExecuteReader())
                {
                    while (r.Read())
                    {
                        heads.Add((r.GetString(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3)));
                    }
                }

                return heads.Select(h => new DuplicateGroup(ContentHash.Parse(h.Hash), h.Size, h.Referenced + h.Managed, h.Managed, h.Referenced, Copies(c, h.Hash)))
                    .ToArray();
            },
            cancellationToken);

    public Task<DuplicateSummary> GetSummaryAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                int groups;
                long extraCopies, extraBytes;
                using (var command = c.Command(null, $"{GroupsCte} SELECT count(*), coalesce(sum(n + m - 1), 0), coalesce(sum(extra), 0) FROM groups"))
                using (var r = command.ExecuteReader())
                {
                    r.Read();
                    groups = r.GetInt32(0);
                    extraCopies = r.GetInt64(1);
                    extraBytes = r.GetInt64(2);
                }

                long candidates;
                using (var command = c.Command(null, $"SELECT count(*) FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id WHERE {CandidateWhere}"))
                {
                    candidates = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
                }

                var shared = (int)c.Scalar<long>(null, """
                    SELECT count(*) FROM (SELECT blob_hash FROM FileLocations WHERE kind = 1 GROUP BY blob_hash HAVING count(DISTINCT item_id) >= 2)
                    """);
                var last = c.Scalar<long?>(null, "SELECT max(finished_utc) FROM BackgroundJobs WHERE job_type = 'DuplicateAnalysis' AND state = 3");
                return new DuplicateSummary(groups, extraCopies, extraBytes, candidates, shared, last?.ToTime());
            },
            cancellationToken);

    private static List<DuplicateCopy> Copies(SqliteConnection c, string hash)
    {
        var copies = new List<DuplicateCopy>();
        var managedItems = new List<DuplicateItemRef>();
        using (var command = c.Command(null, """
            SELECT DISTINCT i.id, i.display_name FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
            WHERE l.kind = 1 AND l.blob_hash = $h AND i.trashed_utc IS NULL ORDER BY i.sort_name, i.id LIMIT 100
            """, ("$h", hash)))
        using (var r = command.ExecuteReader())
        {
            while (r.Read())
            {
                managedItems.Add(new DuplicateItemRef(r.GetString(0).ToGuid(), r.GetString(1)));
            }
        }

        if (managedItems.Count > 0)
        {
            var status = (BlobVerificationStatus)(c.Scalar<long?>(null, "SELECT verify_status FROM ManagedBlobs WHERE hash = $h", ("$h", hash)) ?? 0);
            var availability = status switch
            {
                BlobVerificationStatus.Missing => AvailabilityStatus.Missing,
                BlobVerificationStatus.Inaccessible => AvailabilityStatus.Inaccessible,
                _ => AvailabilityStatus.Available,
            };
            copies.Add(new DuplicateCopy(StorageKind.Managed, null, null, availability, managedItems));
        }

        using (var command = c.Command(null, $"""
            SELECT l.id, l.path, l.availability, i.id, i.display_name
            FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
            WHERE {LiveReferenced} AND {FreshHash} AND l.content_hash = $h
            ORDER BY l.path_key LIMIT 500
            """, ("$h", hash)))
        using (var r = command.ExecuteReader())
        {
            while (r.Read())
            {
                copies.Add(new DuplicateCopy(StorageKind.Referenced, r.GetString(0).ToGuid(), r.GetString(1), (AvailabilityStatus)r.GetInt32(2),
                    [new DuplicateItemRef(r.GetString(3).ToGuid(), r.GetString(4))]));
            }
        }

        return copies;
    }
}
