using ArchiveX.Application.Catalog;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Dashboard numbers straight from the catalog. Managed storage counts every stored blob once
/// (deduplicated bytes ArchiveX actually holds). Referenced bytes are sizes of files ArchiveX
/// does not store and are reported separately.
/// </summary>
public sealed class SqliteCatalogStatistics : ICatalogStatistics
{
    /// <summary>
    /// The dashboard statement (internal for query-plan tests). Phase 8: every count is an index range
    /// (<c>storage_presence IN (...)</c> is the same test as the former bit mask, which no index could serve), and
    /// referenced bytes are "all referenced copies (covering index) minus those of trashed items (small set)" instead of
    /// a join over every location. Measurements: docs/PERFORMANCE.md.
    /// </summary>
    internal const string Sql = """
        SELECT
            (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL),
            (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND storage_presence IN (1, 3)),
            (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND storage_presence IN (2, 3)),
            (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NOT NULL),
            (SELECT coalesce(sum(size_bytes), 0) FROM ManagedBlobs),
            (SELECT coalesce(sum(size_bytes), 0) FROM FileLocations INDEXED BY IX_FileLocations_RefSize WHERE kind = 2)
              - (SELECT coalesce(sum(l.size_bytes), 0) FROM LibraryItems i CROSS JOIN FileLocations l ON l.item_id = i.id
                 WHERE i.trashed_utc IS NOT NULL AND l.kind = 2),
            (SELECT count(*) FROM Collections),
            (SELECT count(*) FROM Tags),
            (SELECT count(*) FROM Sources)
        """;

    private readonly SqliteExecutor _db;

    public SqliteCatalogStatistics(SqliteExecutor db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<CatalogStatistics> GetAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, Sql);
                using var r = command.ExecuteReader();
                r.Read();
                return new CatalogStatistics(
                    r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
                    r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8));
            },
            cancellationToken);
}
