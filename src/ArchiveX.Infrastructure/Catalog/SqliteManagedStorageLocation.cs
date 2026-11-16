using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>Vault root stored as a library setting; defaults to <see cref="IAppPaths.DefaultVaultDirectory"/>.</summary>
public sealed class SqliteManagedStorageLocation : IManagedStorageLocation
{
    private readonly SqliteExecutor _db;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;

    public SqliteManagedStorageLocation(SqliteExecutor db, IAppPaths paths, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<string> GetRootAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.VaultRoot(c, null, _paths), cancellationToken);

    public Task SetRootAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path.Trim()))
        {
            throw new ArgumentException("The vault folder must be an absolute path.", nameof(path));
        }

        var full = Path.GetFullPath(path.Trim());
        return _db.WriteAsync(
            (c, tx) =>
            {
                var current = LibrarySettings.VaultRoot(c, tx, _paths);
                if (string.Equals(Domain.Library.PathKey.From(current), Domain.Library.PathKey.From(full), StringComparison.Ordinal))
                {
                    return;
                }

                if (c.Scalar<long>(tx, "SELECT count(*) FROM ManagedBlobs") > 0)
                {
                    throw new CatalogConflictException(
                        "The vault already contains files. ArchiveX does not move stored data automatically, so the location cannot be changed.");
                }

                using (var command = c.Command(tx, "SELECT root_path FROM Sources"))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (LibrarySettings.Overlaps(full, reader.GetString(0)))
                        {
                            throw new CatalogConflictException($"The vault cannot overlap the referenced folder '{reader.GetString(0)}'.");
                        }
                    }
                }

                Directory.CreateDirectory(full);
                LibrarySettings.Set(c, tx, LibrarySettings.VaultRootKey, full);
                ActivityWriter.Insert(c, tx, _clock, new NewActivity(ActivityCategory.Maintenance, ActivityResult.Succeeded, "vault.relocated",
                    $"Managed vault location changed from {current} to {full}")
                {
                    Arguments = [current, full],
                });
            },
            cancellationToken);
    }
}
