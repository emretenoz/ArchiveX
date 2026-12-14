using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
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

    private readonly PathProtection _protection;

    public SqliteManagedStorageLocation(SqliteExecutor db, IAppPaths paths, IClock clock, PathProtection protection)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _protection = protection ?? throw new ArgumentNullException(nameof(protection));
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

        var check = PathPolicy.Check(path);
        if (!check.IsValid)
        {
            throw new ArgumentException(PathPolicy.Describe(check, "vault folder"), nameof(path));
        }

        var full = check.FullPath!;
        if (string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The vault must be a folder, not the root of a drive or share.", nameof(path));
        }

        // ADR-171: never a system folder (not asked about ArchiveX's own folders, which the next check covers).
        if (_protection.Classify(full) == ProtectionKind.Critical)
        {
            throw new CatalogConflictException("The vault cannot be placed in a system folder.");
        }

        // Phase 9: inside ArchiveX's data folder only the default vault location (or a folder below it) is allowed, so the
        // vault's staging/blobs/quarantine folders can never mix with the database, logs or cache.
        if (SafeFileSystem.OverlapsResolved(full, _paths.Root) && !PathPolicy.IsWithin(_paths.DefaultVaultDirectory, full))
        {
            throw new CatalogConflictException("The vault cannot be placed in or around ArchiveX's data folder, except at its default location.");
        }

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
