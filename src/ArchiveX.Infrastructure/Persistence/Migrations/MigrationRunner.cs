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
            backup = Backup(connection, current, latest);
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
            connection.Execute(transaction, migration.Sql);
            connection.Execute(transaction,
                $"INSERT INTO {BookkeepingTable} (version, name, checksum, applied_utc) VALUES ($v, $n, $c, $t)",
                ("$v", migration.Version), ("$n", migration.Name), ("$c", migration.Checksum), ("$t", _clock.UtcNow.ToDb()));
            connection.Execute(transaction,
                "PRAGMA user_version = " + migration.Version.ToString(CultureInfo.InvariantCulture));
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

    private string Backup(SqliteConnection connection, int fromVersion, int toVersion)
    {
        Directory.CreateDirectory(_paths.DatabaseBackupsDirectory);
        var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var path = UniquePath(Path.Combine(_paths.DatabaseBackupsDirectory, $"archivex-v{fromVersion}-before-v{toVersion}-{stamp}.db"));
        DatabaseBackup.Write(connection, path, _paths.Root);
        _logger.LogInformation("Database backed up to {Path} before migration", path);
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

internal static class DatabaseBackup
{
    /// <summary>
    /// Consistent copy via SQLite's online backup API. Refuses to overwrite an existing file. With <paramref name="dataRoot"/>
    /// (ArchiveX's own backups folder), every folder between the data root and the destination must be a real folder and stays
    /// pinned while the backup is written (Phase 9), so a link cannot redirect the copy of the catalog elsewhere.
    /// </summary>
    public static void Write(SqliteConnection source, string destinationPath, string? dataRoot = null)
    {
        destinationPath = PathPolicy.Require(destinationPath, "backup path");
        if (File.Exists(destinationPath))
        {
            throw new IOException($"Backup destination already exists: {destinationPath}");
        }

        var folder = Path.GetDirectoryName(destinationPath)!;
        using var pinned = dataRoot is not null && PathPolicy.IsWithin(dataRoot, folder, allowEqual: false)
            ? OwnedDirectory.Open(dataRoot, Path.GetRelativePath(Path.GetFullPath(dataRoot), folder))
            : null;
        Directory.CreateDirectory(folder);
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        using var destination = new SqliteConnection(cs);
        destination.Open();
        source.BackupDatabase(destination);

        // A backup is a single self-contained file: rollback-journal mode, so it can be opened read-only for validation
        // without -wal/-shm companions (the live database stays in WAL mode).
        using var command = destination.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = DELETE";
        command.ExecuteScalar();
    }

    /// <summary>Applied migrations recorded in a database (empty when it has no ArchiveX history table).</summary>
    public static IReadOnlyDictionary<int, (string Name, string Checksum)> ReadHistory(SqliteConnection connection)
    {
        var hasTable = connection.Scalar<long>(null,
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $name", ("$name", MigrationRunner.BookkeepingTable)) > 0;
        var result = new Dictionary<int, (string, string)>();
        if (!hasTable)
        {
            return result;
        }

        using var command = connection.Command(null, $"SELECT version, name, checksum FROM {MigrationRunner.BookkeepingTable}");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));
        }

        return result;
    }

    /// <summary>Problems with a recorded migration history compared with the scripts shipped in this build (read-only).</summary>
    public static IReadOnlyList<string> VerifyHistory(IReadOnlyDictionary<int, (string Name, string Checksum)> applied, IReadOnlyList<Migration> known)
    {
        var problems = new List<string>();
        if (applied.Count == 0)
        {
            problems.Add("No ArchiveX migration history was found.");
            return problems;
        }

        var max = applied.Keys.Max();
        if (max > known.Count)
        {
            problems.Add($"Schema version {max} was written by a newer ArchiveX (this build supports up to {known.Count}).");
        }

        if (!applied.Keys.Order().SequenceEqual(Enumerable.Range(1, applied.Count)))
        {
            problems.Add("The migration history has gaps.");
        }

        foreach (var (version, (name, checksum)) in applied.Where(a => a.Key >= 1 && a.Key <= known.Count).OrderBy(a => a.Key))
        {
            if (!string.Equals(known[version - 1].Checksum, checksum, StringComparison.Ordinal))
            {
                problems.Add($"Applied migration {version} ({name}) does not match the script shipped with this build.");
            }
        }

        return problems;
    }
}
