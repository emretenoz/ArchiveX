using ArchiveX.Application.Abstractions;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Opens connections to the library database with the per-connection settings ArchiveX relies on:
/// foreign keys enforced, a busy timeout for concurrent writers, and <c>synchronous=FULL</c>
/// (durability over speed). WAL mode is persistent and is enabled by the migration runner.
/// </summary>
public sealed class SqliteConnectionFactory
{
    private readonly string _connectionString;
    private volatile bool _directoryReady;

    public SqliteConnectionFactory(IAppPaths paths)
        : this(paths?.DatabaseFile ?? throw new ArgumentNullException(nameof(paths)))
    {
    }

    public SqliteConnectionFactory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public string DatabasePath { get; }

    /// <summary>Test seam (fault injection): runs on every opened connection, e.g. <c>PRAGMA max_page_count</c> to simulate a full drive.</summary>
    internal Action<SqliteConnection>? OnOpen { get; set; }

    public SqliteConnection Open()
    {
        // Phase 11: a connection opened on the UI thread means a database call that blocks it (reported, not refused).
        ArchiveX.Application.Abstractions.UiThreadGuard.Check("database connection");
        return OpenCore();
    }

    private SqliteConnection OpenCore()
    {
        // Created once per factory instead of a file-system call on every pooled open; a folder removed while ArchiveX
        // runs makes the open fail with an error instead of silently creating an empty database.
        if (!_directoryReady)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
            _directoryReady = true;
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL; PRAGMA journal_size_limit = 67108864;";
            command.ExecuteNonQuery();
            OnOpen?.Invoke(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
