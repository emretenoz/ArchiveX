using ArchiveX.Application.Abstractions;
using ArchiveX.Domain.Library;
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

    /// <summary>True when one path is the other or contains it.</summary>
    public static bool Overlaps(string pathA, string pathB)
    {
        var a = WithSeparator(PathKey.From(pathA));
        var b = WithSeparator(PathKey.From(pathB));
        return a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
    }

    private static string WithSeparator(string key) => key.EndsWith('\\') ? key : key + "\\";
}
