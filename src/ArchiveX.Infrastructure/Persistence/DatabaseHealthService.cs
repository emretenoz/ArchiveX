using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Database checks (quick/full), verified backups and staged restore. Checks open their own connection and work even
/// when the library failed to initialize (that is when they matter most). Nothing here modifies the live database
/// except recording results; restores are applied by <see cref="DatabaseRestorer"/> at the next start.
/// </summary>
public sealed class DatabaseHealthService : IDatabaseHealth
{
    private const int MaxRowsPerCheck = 100;

    private readonly SqliteConnectionFactory _factory;
    private readonly ILibraryDatabase _database;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly IActivityLog _activity;
    private readonly ILogger<DatabaseHealthService> _logger;
    private readonly IReadOnlyList<Migration> _migrations;

    public DatabaseHealthService(SqliteConnectionFactory factory, ILibraryDatabase database, IAppPaths paths, IClock clock, IActivityLog activity, ILogger<DatabaseHealthService> logger)
        : this(factory, database, paths, clock, activity, logger, EmbeddedMigrations.All)
    {
    }

    internal DatabaseHealthService(SqliteConnectionFactory factory, ILibraryDatabase database, IAppPaths paths, IClock clock, IActivityLog activity, ILogger<DatabaseHealthService> logger, IReadOnlyList<Migration> migrations)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
    }

    public async Task<DatabaseCheckReport> CheckAsync(DatabaseCheckLevel level, Guid? jobId = null, CancellationToken cancellationToken = default)
    {
        var report = await Task.Run(() => Check(level, cancellationToken), cancellationToken).ConfigureAwait(false);
        await RecordAsync(Target(level), report.Status, JsonSerializer.Serialize(report, JobJson.Options), jobId).ConfigureAwait(false);
        await TryRecordActivityAsync(new NewActivity(ActivityCategory.Database,
            report.Status switch { HealthStatus.Healthy => ActivityResult.Succeeded, HealthStatus.Warning => ActivityResult.Warning, _ => ActivityResult.Failed },
            level == DatabaseCheckLevel.Full ? "database.check.full" : "database.check.quick",
            $"Database {(level == DatabaseCheckLevel.Full ? "full" : "quick")} check: {report.Status} ({report.Findings.Count} finding(s)).")
        {
            JobId = jobId,
            Arguments = [report.Status.ToString(), report.Findings.Count.ToString(CultureInfo.InvariantCulture)],
            ErrorDetails = report.Findings.Count == 0 ? null : string.Join("\n", report.Findings.Take(10).Select(f => $"{f.Check}: {f.Message}")),
        }).ConfigureAwait(false);
        return report;
    }

    public Task<DatabaseCheckReport?> GetLastReportAsync(DatabaseCheckLevel level, CancellationToken cancellationToken = default) =>
        Task.Run(
            () =>
            {
                if (_database.State != DatabaseState.Ready)
                {
                    return null;
                }

                using var connection = _factory.Open();
                var json = connection.Scalar<string>(null,
                    "SELECT details FROM IntegrityChecks WHERE target_kind = $k ORDER BY checked_utc DESC, id DESC LIMIT 1",
                    ("$k", Target(level)));
                if (json is null)
                {
                    return null;
                }

                try
                {
                    return JsonSerializer.Deserialize<DatabaseCheckReport>(json, JobJson.Options);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "A recorded database check could not be read");
                    return null;
                }
            },
            cancellationToken);

    public async Task<BackupValidation> CreateVerifiedBackupAsync(string reason, CancellationToken cancellationToken = default)
    {
        var safeReason = new string((reason ?? "manual").Where(char.IsAsciiLetterOrDigit).Take(24).ToArray());
        var validation = await Task.Run(
            () =>
            {
                Directory.CreateDirectory(_paths.DatabaseBackupsDirectory);
                var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                var path = MigrationRunner.UniquePath(Path.Combine(_paths.DatabaseBackupsDirectory,
                    $"archivex-v{_database.SchemaVersion}-{(safeReason.Length == 0 ? "manual" : safeReason)}-{stamp}.db"));
                using (var connection = _factory.Open())
                {
                    DatabaseBackup.Write(connection, path, _paths.Root);
                }

                _logger.LogInformation("Database backup written to {Path}", path);
                return Validate(path, cancellationToken);
            },
            cancellationToken).ConfigureAwait(false);

        await RecordAsync(IntegrityTargets.Backup, validation.IsRestorable ? HealthStatus.Healthy : HealthStatus.Error,
            JsonSerializer.Serialize(validation with { Path = Path.GetFileName(validation.Path) }, JobJson.Options), null).ConfigureAwait(false);
        await TryRecordActivityAsync(new NewActivity(ActivityCategory.Database,
            validation.IsRestorable ? ActivityResult.Succeeded : ActivityResult.Failed, "database.backup.created",
            validation.IsRestorable
                ? $"Database backup created and verified: {Path.GetFileName(validation.Path)}"
                : $"Database backup created but failed verification: {string.Join("; ", validation.Problems)}")
        {
            Arguments = [Path.GetFileName(validation.Path)],
        }).ConfigureAwait(false);
        return validation;
    }

    public IReadOnlyList<BackupInfo> ListBackups()
    {
        if (!Directory.Exists(_paths.DatabaseBackupsDirectory))
        {
            return [];
        }

        return new DirectoryInfo(_paths.DatabaseBackupsDirectory)
            .EnumerateFiles("*.db", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupInfo(f.FullName, f.Name, f.Length, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)))
            .ToArray();
    }

    public Task<BackupValidation> ValidateBackupAsync(string backupPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        return Task.Run(() => Validate(Path.GetFullPath(backupPath), cancellationToken), cancellationToken);
    }

    public async Task<ScheduledRestore> ScheduleRestoreAsync(BackupValidation validation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validation);
        if (!validation.IsRestorable)
        {
            throw new InvalidOperationException("Only a backup that passed validation can be restored.");
        }

        var full = Path.GetFullPath(validation.Path);
        var backupsRoot = Path.GetFullPath(_paths.DatabaseBackupsDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(backupsRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only backups inside the ArchiveX backups folder can be restored.");
        }

        var current = await Task.Run(() => Sha256Of(full), cancellationToken).ConfigureAwait(false);
        if (!string.Equals(current, validation.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The backup changed after it was validated. Validate it again.");
        }

        var scheduled = new ScheduledRestore(full, validation.Sha256, _clock.UtcNow);
        DatabaseRestorer.WriteMarker(_paths, scheduled);
        _logger.LogWarning("Database restore from {Backup} scheduled for the next start", full);
        await TryRecordActivityAsync(new NewActivity(ActivityCategory.Recovery, ActivityResult.Info, "recovery.restore.scheduled",
            $"Restore of the library database from {Path.GetFileName(full)} scheduled for the next start.")
        {
            Arguments = [Path.GetFileName(full)],
        }).ConfigureAwait(false);
        return scheduled;
    }

    public ScheduledRestore? GetScheduledRestore() => DatabaseRestorer.ReadMarker(_paths);

    public bool CancelScheduledRestore() => DatabaseRestorer.DeleteMarker(_paths);

    public RestoreOutcome? GetLastRestoreOutcome() => DatabaseRestorer.ReadOutcome(_paths);

    internal static string Sha256Of(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static string Target(DatabaseCheckLevel level) => level == DatabaseCheckLevel.Full ? IntegrityTargets.DatabaseFull : IntegrityTargets.DatabaseQuick;

    private DatabaseCheckReport Check(DatabaseCheckLevel level, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var findings = new List<DatabaseFinding>();
        var schemaVersion = 0;
        try
        {
            using var connection = _factory.Open();
            var pragma = level == DatabaseCheckLevel.Full ? "integrity_check" : "quick_check";
            RunLines(connection, $"PRAGMA {pragma}({MaxRowsPerCheck})", line =>
            {
                if (!string.Equals(line, "ok", StringComparison.Ordinal))
                {
                    findings.Add(new(pragma, HealthStatus.Error, line));
                }
            });
            ct.ThrowIfCancellationRequested();

            using (var command = connection.Command(null, "PRAGMA foreign_key_check"))
            using (var reader = command.ExecuteReader())
            {
                var n = 0;
                while (reader.Read() && n++ < MaxRowsPerCheck)
                {
                    findings.Add(new("foreign_key_check", HealthStatus.Error,
                        $"Table {reader.GetString(0)} row {reader.GetValue(1)} references a missing row in {reader.GetString(2)}."));
                }
            }

            ct.ThrowIfCancellationRequested();
            var history = DatabaseBackup.ReadHistory(connection);
            schemaVersion = history.Count == 0 ? 0 : history.Keys.Max();
            foreach (var problem in DatabaseBackup.VerifyHistory(history, _migrations))
            {
                findings.Add(new("migrations", HealthStatus.Error, problem));
            }

            var userVersion = connection.Scalar<long>(null, "PRAGMA user_version");
            if (userVersion != schemaVersion)
            {
                findings.Add(new("schema_version", HealthStatus.Warning, $"PRAGMA user_version is {userVersion} but the migration history ends at {schemaVersion}."));
            }

            if (schemaVersion < _migrations.Count && schemaVersion > 0)
            {
                findings.Add(new("schema_version", HealthStatus.Warning, $"Schema version {schemaVersion} is older than this build's {_migrations.Count}; restart ArchiveX to migrate."));
            }

            var mode = connection.Scalar<string>(null, "PRAGMA journal_mode");
            if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new("journal_mode", HealthStatus.Warning, $"Journal mode is '{mode}' instead of WAL."));
            }

            if (level == DatabaseCheckLevel.Full && schemaVersion > 0)
            {
                ct.ThrowIfCancellationRequested();
                FullChecks(connection, findings);
            }
        }
        catch (SqliteException ex)
        {
            // SQLITE_CORRUPT (11) / SQLITE_NOTADB (26) and friends: the file itself is damaged.
            findings.Add(new("open", HealthStatus.Error, $"SQLite error {ex.SqliteErrorCode}: {ex.Message}"));
        }

        var status = findings.Count == 0 ? HealthStatus.Healthy
            : findings.Any(f => f.Severity == HealthStatus.Error) ? HealthStatus.Error : HealthStatus.Warning;
        var report = new DatabaseCheckReport(level, status, findings, schemaVersion, _migrations.Count,
            FileLength(_factory.DatabasePath), FileLength(_factory.DatabasePath + "-wal"), watch.ElapsedMilliseconds, _clock.UtcNow);
        _logger.LogInformation("Database {Level} check: {Status}, {Findings} finding(s), {Elapsed} ms", level, status, findings.Count, watch.ElapsedMilliseconds);
        return report;
    }

    private static void FullChecks(SqliteConnection connection, List<DatabaseFinding> findings)
    {
        try
        {
            using var transaction = connection.BeginTransaction();
            connection.Execute(transaction, "INSERT INTO ItemSearch (ItemSearch) VALUES ('integrity-check')");
            transaction.Rollback();
        }
        catch (SqliteException ex)
        {
            findings.Add(new("search_index", HealthStatus.Warning, "The search index is damaged (rebuild it from the Integrity Center): " + ex.Message));
        }

        var unindexed = connection.Scalar<long>(null,
            "SELECT count(*) FROM LibraryItems i WHERE NOT EXISTS (SELECT 1 FROM IndexDocuments d WHERE d.item_id = i.id)");
        if (unindexed > 0)
        {
            findings.Add(new("search_index", HealthStatus.Warning, $"{unindexed} item(s) are missing from the search index (rebuild it from the Integrity Center)."));
        }

        var withoutCopies = connection.Scalar<long>(null,
            "SELECT count(*) FROM LibraryItems i WHERE NOT EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = i.id)");
        if (withoutCopies > 0)
        {
            findings.Add(new("locations", HealthStatus.Warning, $"{withoutCopies} item(s) have no recorded physical copy."));
        }
    }

    private static void RunLines(SqliteConnection connection, string sql, Action<string> line)
    {
        using var command = connection.Command(null, sql);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            line(reader.GetString(0));
        }
    }

    private BackupValidation Validate(string path, CancellationToken ct)
    {
        var problems = new List<string>();
        long items = 0, blobs = 0, locations = 0, collections = 0, tags = 0;
        var version = 0;
        var sha = string.Empty;
        long size = 0;
        if (!File.Exists(path))
        {
            problems.Add("The backup file does not exist.");
        }
        else
        {
            size = new FileInfo(path).Length;
            sha = Sha256Of(path);
            ct.ThrowIfCancellationRequested();
            try
            {
                using var connection = OpenReadOnly(path);
                RunLines(connection, $"PRAGMA integrity_check({MaxRowsPerCheck})", line =>
                {
                    if (!string.Equals(line, "ok", StringComparison.Ordinal))
                    {
                        problems.Add("integrity_check: " + line);
                    }
                });
                var history = DatabaseBackup.ReadHistory(connection);
                version = history.Count == 0 ? 0 : history.Keys.Max();
                problems.AddRange(DatabaseBackup.VerifyHistory(history, _migrations));
                if (history.Count > 0)
                {
                    items = Count(connection, "LibraryItems");
                    blobs = Count(connection, "ManagedBlobs");
                    locations = Count(connection, "FileLocations");
                    collections = Count(connection, "Collections");
                    tags = Count(connection, "Tags");
                }
            }
            catch (SqliteException ex)
            {
                problems.Add($"The backup cannot be read (SQLite error {ex.SqliteErrorCode}): {ex.Message}");
            }
            finally
            {
                SqliteConnection.ClearAllPools();
            }
        }

        return new BackupValidation(path, problems.Count == 0, version, problems, items, blobs, locations, collections, tags, sha, size, _clock.UtcNow);
    }

    internal static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static long Count(SqliteConnection connection, string table) =>
        connection.Scalar<long>(null, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $t", ("$t", table)) == 0
            ? 0
            : connection.Scalar<long>(null, table switch
            {
                "LibraryItems" => "SELECT count(*) FROM LibraryItems",
                "ManagedBlobs" => "SELECT count(*) FROM ManagedBlobs",
                "FileLocations" => "SELECT count(*) FROM FileLocations",
                "Collections" => "SELECT count(*) FROM Collections",
                "Tags" => "SELECT count(*) FROM Tags",
                _ => throw new ArgumentOutOfRangeException(nameof(table)),
            });

    private static long FileLength(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private async Task RecordAsync(string target, HealthStatus status, string details, Guid? jobId)
    {
        if (_database.State != DatabaseState.Ready)
        {
            return;
        }

        try
        {
            await Task.Run(() =>
            {
                using var connection = _factory.Open();
                using var transaction = connection.BeginTransaction(deferred: false);
                connection.Execute(transaction, """
                    INSERT INTO IntegrityChecks (target_kind, result, details, checked_utc, job_id) VALUES ($k, $r, $d, $t, $j)
                    """,
                    ("$k", target), ("$r", (int)status), ("$d", details), ("$t", _clock.UtcNow.ToDb()), ("$j", jobId?.ToDb()));
                transaction.Commit();
            }).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "Could not record the {Target} result (the database may be damaged)", target);
        }
    }

    private async Task TryRecordActivityAsync(NewActivity activity)
    {
        if (_database.State != DatabaseState.Ready)
        {
            return;
        }

        try
        {
            await _activity.RecordAsync(activity, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not record activity {Kind}", activity.Kind);
        }
    }
}
