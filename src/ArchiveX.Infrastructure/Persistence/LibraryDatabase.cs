using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence;

public sealed class LibraryDatabase : ILibraryDatabase, IDisposable
{
    private readonly SqliteConnectionFactory _factory;
    private readonly MigrationRunner _runner;
    private readonly ILogger<LibraryDatabase> _logger;
    private readonly IReadOnlyList<Migration> _migrations;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _refused;

    public LibraryDatabase(SqliteConnectionFactory factory, MigrationRunner runner, ILogger<LibraryDatabase> logger)
        : this(factory, runner, logger, EmbeddedMigrations.All)
    {
    }

    internal LibraryDatabase(SqliteConnectionFactory factory, MigrationRunner runner, ILogger<LibraryDatabase> logger, IReadOnlyList<Migration> migrations)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
    }

    public DatabaseState State { get; private set; }

    public string? FailureReason { get; private set; }

    public int SchemaVersion { get; private set; }

    /// <summary>Highest schema version this build can open (the last embedded migration).</summary>
    public int SupportedSchemaVersion => _migrations.Count == 0 ? 0 : _migrations[^1].Version;

    public string DatabasePath => _factory.DatabasePath;

    /// <summary>
    /// Marks the database as unavailable without opening the file (data compatibility check failed, ADR-056).
    /// The database file is not touched; the UI shows <paramref name="reason"/>.
    /// </summary>
    public void RefuseToOpen(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        _refused = true;
        State = DatabaseState.Failed;
        FailureReason = reason;
        _logger.LogError("Library database not opened: {Reason}", reason);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _initGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (State == DatabaseState.Ready)
            {
                return;
            }

            if (State == DatabaseState.Failed && _refused)
            {
                return;
            }

            var result = await Task.Run(() => _runner.Run(_migrations), cancellationToken).ConfigureAwait(false);
            SchemaVersion = result.ToVersion;
            FailureReason = null;
            State = DatabaseState.Ready;
            _logger.LogInformation("Library database ready at schema version {Version}", SchemaVersion);
        }
        catch (Exception ex) when (ex is DatabaseSchemaException or SqliteException or IOException or UnauthorizedAccessException)
        {
            State = DatabaseState.Failed;
            FailureReason = ex.Message;
            _logger.LogError(ex, "Library database could not be initialized");
        }
        finally
        {
            _initGate.Release();
        }
    }

    public Task<DatabaseIntegrityReport> CheckIntegrityAsync(CancellationToken cancellationToken = default)
    {
        EnsureReady();
        return Task.Run(
            () =>
            {
                using var connection = _factory.Open();
                var problems = new List<string>();

                using (var command = connection.Command(null, "PRAGMA integrity_check"))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        var line = reader.GetString(0);
                        if (!string.Equals(line, "ok", StringComparison.Ordinal))
                        {
                            problems.Add("integrity_check: " + line);
                        }
                    }
                }

                using (var command = connection.Command(null, "PRAGMA foreign_key_check"))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        problems.Add($"foreign_key_check: table {reader.GetString(0)} row {reader.GetValue(1)} references {reader.GetString(2)}");
                    }
                }

                try
                {
                    connection.Execute(null, "INSERT INTO ItemSearch (ItemSearch) VALUES ('integrity-check')");
                }
                catch (SqliteException ex)
                {
                    problems.Add("search index: " + ex.Message);
                }

                var unindexed = connection.Scalar<long>(null,
                    "SELECT count(*) FROM LibraryItems i WHERE NOT EXISTS (SELECT 1 FROM IndexDocuments d WHERE d.item_id = i.id)");
                if (unindexed > 0)
                {
                    problems.Add($"search index: {unindexed} item(s) are not indexed");
                }

                return new DatabaseIntegrityReport(problems.Count == 0, problems);
            },
            cancellationToken);
    }

    public Task BackupAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        EnsureReady();
        return Task.Run(
            () =>
            {
                using var connection = _factory.Open();
                DatabaseBackup.Write(connection, destinationPath);
                _logger.LogInformation("Database backed up to {Path}", destinationPath);
            },
            cancellationToken);
    }

    public void Dispose() => _initGate.Dispose();

    private void EnsureReady()
    {
        if (State != DatabaseState.Ready)
        {
            throw new InvalidOperationException("The library database is not initialized.");
        }
    }
}
