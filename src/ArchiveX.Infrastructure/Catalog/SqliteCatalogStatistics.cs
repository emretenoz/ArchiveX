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
    private readonly SqliteExecutor _db;

    public SqliteCatalogStatistics(SqliteExecutor db) => _db = db ?? throw new ArgumentNullException(nameof(db));

    public Task<CatalogStatistics> GetAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, """
                    SELECT
                        (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL),
                        (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND (storage_presence & 1) = 1),
                        (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND (storage_presence & 2) = 2),
                        (SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NOT NULL),
                        (SELECT coalesce(sum(size_bytes), 0) FROM ManagedBlobs),
                        (SELECT coalesce(sum(l.size_bytes), 0) FROM FileLocations l JOIN LibraryItems i ON i.id = l.item_id
                            WHERE l.kind = 2 AND i.trashed_utc IS NULL),
                        (SELECT count(*) FROM Collections),
                        (SELECT count(*) FROM Tags),
                        (SELECT count(*) FROM Sources)
                    """);
                using var r = command.ExecuteReader();
                r.Read();
                return new CatalogStatistics(
                    r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
                    r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8));
            },
            cancellationToken);
}
