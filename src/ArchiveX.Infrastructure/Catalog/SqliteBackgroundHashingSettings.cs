using ArchiveX.Application.Integrity;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>The background hashing switch, stored in the library's <c>Settings</c> table (it travels with the catalog and its backups).</summary>
public sealed class SqliteBackgroundHashingSettings : IBackgroundHashingSettings
{
    public const string Key = "integrity.background_hashing";

    private readonly SqliteExecutor _db;

    public SqliteBackgroundHashingSettings(SqliteExecutor db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.Get(c, null, Key) == "1", cancellationToken);

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => LibrarySettings.Set(c, tx, Key, enabled ? "1" : "0"), cancellationToken);
}
