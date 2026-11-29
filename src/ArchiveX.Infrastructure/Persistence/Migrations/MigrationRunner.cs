using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence.Migrations;

public sealed record MigrationResult(int FromVersion, int ToVersion, string? BackupPath)
{
    public bool Applied => ToVersion > FromVersion;
}

/// <summary>
/// Applies forward-only migrations. Safety rules:
/// <list type="bullet">
/// <item>Each migration runs in its own transaction together with its bookkeeping row.</item>
/// <item>An existing database is backed up (online backup) before any pending migration runs.</item>
/// <item>A database written by a newer ArchiveX, or whose applied scripts changed, is never modified.</item>
/// <item>A SQLite file that is not an ArchiveX database is never modified.</item>
/// </list>
/// </summary>
public sealed class MigrationRunner
{
    internal const string BookkeepingTable = "schema_migrations";

    private readonly SqliteConnectionFactory _factory;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<MigrationRunner> _logger;

    public MigrationRunner(SqliteConnectionFactory factory, IAppPaths paths, IClock clock, ILogger<MigrationRunner> logger)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public MigrationResult Run(IReadOnlyList<Migration> migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        ValidateSequence(migrations);

        using var connection = _factory.Open();
        var applied = ReadApplied(connection);
        var current = applied.Count == 0 ? 0 : applied.Keys.Max();
        var latest = migrations.Count == 0 ? 0 : migrations[^1].Version;

        VerifyApplied(applied, migrations, latest);

        var pending = migrations.Where(m => m.Version > current).ToArray();
        if (pending.Length == 0)
        {
            EnableWal(connection);
            return new MigrationResult(current, current, null);
        }

        string? backup = null;
        if (applied.Count > 0)
        {
            // The fingerprint and modified time below describe the main database file. Committed pages can still be in the WAL, and
            // they reach the main file whenever a connection happens to checkpoint — so the same database could fingerprint
            // differently from one start to the next (a needless second backup; seen as a load-dependent test failure). Moving the
            // WAL into the main file first makes the file describe the whole database.
            connection.Execute(null, "PRAGMA wal_checkpoint(TRUNCATE)");
            // CHECK2-035: after a failed migration the database is unchanged, so the backup taken before the attempt still describes it;
            // a new full copy on every start would fill the drive. It is reused while it is newer than the database file.
            backup = ExistingBackup(current, latest) ?? Backup(connection, current, latest);
        }

        EnableWal(connection);
        CreateBookkeeping(connection);
        foreach (var migration in pending)
        {
            Apply(connection, migration);
        }

        _logger.LogInformation("Database migrated from version {From} to {To}", current, latest);
        return new MigrationResult(current, latest, backup);
    }

    private static void ValidateSequence(IReadOnlyList<Migration> migrations)
    {
        for (var i = 0; i < migrations.Count; i++)
        {
            if (migrations[i].Version != i + 1)
            {
                throw new InvalidOperationException(
                    $"Migrations must be numbered 1..n without gaps; found version {migrations[i].Version} at position {i + 1}.");
            }
        }
    }

    private static Dictionary<int, (string Name, string Checksum)> ReadApplied(SqliteConnection connection)
    {
        var hasBookkeeping = connection.Scalar<long>(null,
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $name",
            ("$name", BookkeepingTable)) > 0;

        if (!hasBookkeeping)
        {
            var otherObjects = connection.Scalar<long>(null,
                "SELECT count(*) FROM sqlite_master WHERE name NOT LIKE 'sqlite_%'");
            if (otherObjects > 0)
            {
                throw new DatabaseSchemaException(
                    "The database file contains tables but no ArchiveX migration history. It was not modified.");
            }

            return [];
        }

        var result = new Dictionary<int, (string, string)>();
        using var command = connection.Command(null, $"SELECT version, name, checksum FROM {BookkeepingTable}");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));
        }

        return result;
    }

    private static void VerifyApplied(Dictionary<int, (string Name, string Checksum)> applied, IReadOnlyList<Migration> known, int latest)
    {
        foreach (var (version, (name, checksum)) in applied.OrderBy(a => a.Key))
        {
            if (version < 1)
            {
                // CHECK2-035: a history row with version 0 or less used to index known[-1] and end in an unexplained crash.
                throw new DatabaseSchemaException($"The migration history has an invalid version ({version}). The database was not modified.");
            }

            if (version > latest)
            {
                throw new DatabaseSchemaException(
                    $"The library database uses schema version {applied.Keys.Max()}, but this ArchiveX version supports up to {latest}. " +
                    "Update ArchiveX. The database was not modified.");
            }

            var migration = known[version - 1];
            if (!string.Equals(migration.Checksum, checksum, StringComparison.Ordinal))
            {
                throw new DatabaseSchemaException(
                    $"Applied migration {version} ({name}) does not match the script shipped with this build. The database was not modified.");
            }
        }

        var expected = Enumerable.Range(1, applied.Count);
        if (!applied.Keys.Order().SequenceEqual(expected))
        {
            throw new DatabaseSchemaException("The migration history has gaps. The database was not modified.");
        }
    }

    private static void EnableWal(SqliteConnection connection)
    {
        var mode = connection.Scalar<string>(null, "PRAGMA journal_mode = WAL");
        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            throw new DatabaseSchemaException($"SQLite refused WAL journal mode (got '{mode}').");
        }
    }

    private static void CreateBookkeeping(SqliteConnection connection) =>
        connection.Execute(null, $"""
            CREATE TABLE IF NOT EXISTS {BookkeepingTable} (
                version     INTEGER NOT NULL PRIMARY KEY,
                name        TEXT    NOT NULL,
                checksum    TEXT    NOT NULL,
                applied_utc INTEGER NOT NULL
            ) STRICT
            """);

    private void Apply(SqliteConnection connection, Migration migration)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            // Check #2 final re-audit (RA-04): a library that already holds a dangling reference (from before foreign keys were
            // enforced, or written by another tool) must not be locked out of every later migration: only violations the migration
            // itself adds roll it back. Pre-existing ones are counted, logged, and left to the repair tools of the opened library.
            var before = ForeignKeyViolations(connection, transaction);

            // Check #2 (found while adding schema 15): one command with the whole script let a statement fail silently once an ALTER
            // TABLE had run before it (the migration was then recorded as applied without its later statements). Each complete
            // statement now runs as its own command, so any failure rolls the migration back.
            foreach (var statement in Statements(migration.Sql))
            {
                connection.Execute(transaction, statement);
            }

            connection.Execute(transaction,
                $"INSERT INTO {BookkeepingTable} (version, name, checksum, applied_utc) VALUES ($v, $n, $c, $t)",
                ("$v", migration.Version), ("$n", migration.Name), ("$c", migration.Checksum), ("$t", _clock.UtcNow.ToDb()));
            connection.Execute(transaction,
                "PRAGMA user_version = " + migration.Version.ToString(CultureInfo.InvariantCulture));

            // CHECK2-035: a migration that leaves a dangling reference is rolled back like one that fails (table rebuilds can do that).
            var after = ForeignKeyViolations(connection, transaction);
            foreach (var (key, count) in after)
            {
                if (count > before.GetValueOrDefault(key))
                {
                    throw new SqliteException($"foreign key violation in table {key.Table} (references {key.Parent}) after the migration", 787);
                }
            }

            if (before.Count > 0)
            {
                _logger.LogWarning("Migration {Version}: {Count} foreign-key violation(s) already existed before it and were left as they were ({Tables})",
                    migration.Version, before.Values.Sum(), string.Join(", ", before.Keys.Select(k => k.Table + "→" + k.Parent)));
            }

            transaction.Commit();
            _logger.LogInformation("Applied migration {Version} {Name}", migration.Version, migration.Name);
        }
        catch (SqliteException ex)
        {
            transaction.Rollback();
            throw new DatabaseSchemaException(
                $"Migration {migration.Version} ({migration.Name}) failed and was rolled back: {ex.Message}", ex);
        }
    }

    /// <summary>Foreign-key violations in the whole database, counted per child table and parent table.</summary>
    private static Dictionary<(string Table, string Parent), long> ForeignKeyViolations(SqliteConnection connection, SqliteTransaction transaction)
    {
        var result = new Dictionary<(string Table, string Parent), long>();
        using var check = connection.Command(transaction, "PRAGMA foreign_key_check");
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            var key = (reader.GetString(0), reader.IsDBNull(2) ? string.Empty : reader.GetString(2));
            result[key] = result.GetValueOrDefault(key) + 1;
        }

        return result;
    }

    /// <summary>
    /// The complete SQL statements of a script, in order, split where SQLite itself says a statement ends (<c>sqlite3_complete</c>:
    /// semicolons inside strings, comments and trigger bodies do not end a statement). Text after the last statement that is only
    /// whitespace or comments is dropped; anything else is returned as a final statement so that it fails loudly.
    /// </summary>
    internal static IReadOnlyList<string> Statements(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var statements = new List<string>();
        var start = 0;
        for (var i = 0; i < sql.Length; i++)
        {
            if (sql[i] != ';')
            {
                continue;
            }

            var candidate = sql[start..(i + 1)];
            if (SQLitePCL.raw.sqlite3_complete(SQLitePCL.utf8z.FromString(candidate)) != 0)
            {
                if (!IsOnlyCommentsOrSpace(candidate[..^1]))
                {
                    statements.Add(candidate);
                }

                start = i + 1;
            }
        }

        if (start < sql.Length && !IsOnlyCommentsOrSpace(sql[start..]))
        {
            statements.Add(sql[start..]);
        }

        return statements;
    }

    private static bool IsOnlyCommentsOrSpace(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
            }
            else if (text[i] == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                var end = text.IndexOf('\n', i);
                i = end < 0 ? text.Length : end + 1;
            }
            else if (text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private const string SourceSuffix = ".source";

    /// <summary>Size and SHA-256 of the first 64 KiB (SQLite header, schema, first pages) of the database file as it is now.</summary>
    private string SourceFingerprint()
    {
        try
        {
            using var stream = new FileStream(_factory.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[Math.Min(stream.Length, 64 * 1024)];
            stream.ReadExactly(head);
            return stream.Length.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(head));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "unreadable:" + Guid.NewGuid().ToString("N"); // never matches: no reuse
        }
    }

    private string? ExistingBackup(int fromVersion, int toVersion)
    {
        try
        {
            var database = new FileInfo(_factory.DatabasePath);
            var wal = new FileInfo(_factory.DatabasePath + "-wal");
            // An empty WAL (just truncated by the checkpoint) holds no change, whatever its modified time says.
            var changed = wal.Exists && wal.Length > 0 && wal.LastWriteTimeUtc > database.LastWriteTimeUtc ? wal.LastWriteTimeUtc : database.LastWriteTimeUtc;
            var existing = Directory.Exists(_paths.DatabaseBackupsDirectory)
                ? new DirectoryInfo(_paths.DatabaseBackupsDirectory).EnumerateFiles($"archivex-v{fromVersion}-before-v{toVersion}-*.db")
                    .Where(f => f.Length > 0 && f.LastWriteTimeUtc >= changed && (f.Attributes & FileAttributes.ReparsePoint) == 0
                        // Round 2 (independent review): a different database copied in with an older modified time must not reuse the
                        // backup of the previous one; the fingerprint taken with the backup has to match the database as it is now.
                        && File.Exists(f.FullName + SourceSuffix) && File.ReadAllText(f.FullName + SourceSuffix) == SourceFingerprint())
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault()
                : null;
            if (existing is not null)
            {
                _logger.LogInformation("Reusing the pre-migration backup {Backup}: the database has not changed since it was taken", existing.Name);
            }

            return existing?.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string Backup(SqliteConnection connection, int fromVersion, int toVersion)
    {
        Directory.CreateDirectory(_paths.DatabaseBackupsDirectory);
        var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var path = UniquePath(Path.Combine(_paths.DatabaseBackupsDirectory, $"archivex-v{fromVersion}-before-v{toVersion}-{stamp}.db"));
        var fingerprint = SourceFingerprint();
        DatabaseBackup.Write(connection, path, _paths.Root);
        _logger.LogInformation("Database backed up to {Path} before migration", path);
        try
        {
            File.WriteAllText(path + SourceSuffix, fingerprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The pre-migration backup's source fingerprint could not be written; it will not be reused");
        }

        try
        {
            // Phase 10: described (not validated: a migration should not wait for a full integrity check) so the inventory can
            // show what it is; it is validated when the user validates or restores it.
            var info = new FileInfo(path);
            new BackupStore(_paths, toVersion).WriteManifest(path, new BackupManifest
            {
                Sha256 = DatabaseHealthService.Sha256Of(path),
                SizeBytes = info.Length,
                SchemaVersion = fromVersion,
                Origin = BackupOrigin.BeforeMigration,
                CreatedUtc = _clock.UtcNow,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The pre-migration backup has no manifest");
        }

        return path;
    }

    internal static string UniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name}-{i}{ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}
