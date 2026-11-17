using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Security;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>Library-scoped settings stored in the database <c>Settings</c> table.</summary>
internal static class LibrarySettings
{
    public const string VaultRootKey = "storage.vault_root";

    public static string? Get(SqliteConnection c, SqliteTransaction? tx, string key) =>
        c.Scalar<string>(tx, "SELECT value FROM Settings WHERE key = $k", ("$k", key));

    public static void Set(SqliteConnection c, SqliteTransaction tx, string key, string? value) =>
        c.Execute(tx, "INSERT INTO Settings (key, value) VALUES ($k, $v) ON CONFLICT (key) DO UPDATE SET value = excluded.value",
            ("$k", key), ("$v", value));

    public static string VaultRoot(SqliteConnection c, SqliteTransaction? tx, IAppPaths paths) =>
        Get(c, tx, VaultRootKey) ?? paths.DefaultVaultDirectory;

    /// <summary>
    /// True when one path is the other or contains it — as written, or after Windows resolves junctions, symbolic links,
    /// <c>subst</c> drives and short names (Phase 9: an alias of the vault must not be registrable as a referenced folder).
    /// </summary>
    public static bool Overlaps(string pathA, string pathB) => SafeFileSystem.OverlapsResolved(pathA, pathB);
}
