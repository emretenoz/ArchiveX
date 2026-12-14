using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence;

public sealed class LibraryDatabase : ILibraryDatabase, IDisposable
{
    private readonly SqliteConnectionFactory _factory;
    private readonly MigrationRunner _runner;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<LibraryDatabase> _logger;
    private readonly IReadOnlyList<Migration> _migrations;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private volatile bool _refused;

    public LibraryDatabase(SqliteConnectionFactory factory, MigrationRunner runner, IAppPaths paths, IClock clock, ILogger<LibraryDatabase> logger)
        : this(factory, runner, paths, clock, logger, EmbeddedMigrations.All)
    {
    }

    internal LibraryDatabase(SqliteConnectionFactory factory, MigrationRunner runner, IAppPaths paths, IClock clock, ILogger<LibraryDatabase> logger, IReadOnlyList<Migration> migrations)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
    }

    public DatabaseState State { get; private set; }

    public string? FailureReason { get; private set; }

    public DatabaseFailureKind FailureKind { get; private set; }

    public bool PreviousSessionEndedUnexpectedly { get; private set; }

    public int SchemaVersion { get; private set; }

    /// <summary>Highest schema version this build can open (the last embedded migration).</summary>
    public int SupportedSchemaVersion => _migrations.Count == 0 ? 0 : _migrations[^1].Version;

    public string DatabasePath => _factory.DatabasePath;

    /// <summary>
    /// Marks the database as unavailable without opening the file (data compatibility check failed, ADR-056, or an interrupted
    /// restore that could not be resolved). The database file is not touched; the UI shows <paramref name="reason"/>.
    /// </summary>
    public void RefuseToOpen(string reason, DatabaseFailureKind kind = DatabaseFailureKind.NewerData)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        _refused = true;
        State = DatabaseState.Failed;
        FailureReason = reason;
        FailureKind = kind;
        _logger.LogError("Library database not opened ({Kind}): {Reason}", kind, reason);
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

            // Phase 10: never write to a damaged database. The cheap probe always runs; the deep one only after an unexpected
            // end of the previous session or when an earlier check recorded damage.
            var unclean = LibraryMarkers.SessionMarkerExists(_paths);
            PreviousSessionEndedUnexpectedly = unclean;
            var damage = LibraryMarkers.ReadDamage(_paths);
            if (damage?.AcceptedUtc is null && LibraryExistedButDatabaseIsMissing() is { } evidence)
            {
                // Check #2 (CHECK2-035, AUD-028): a missing or empty database file is a new library only when nothing shows that a library
                // existed. With backups or a data-version marker, creating an empty catalog would silently hide the user's library: the
                // library stays closed and Recovery offers the backups; "accept" there starts an empty library deliberately.
                TryMark(() => LibraryMarkers.WriteDamage(_paths, new DatabaseDamageRecord(_clock.UtcNow, "missing", DatabaseCheckLevel.Quick, [evidence])));
                Fail(DatabaseFailureKind.Damaged,
                    "The library database file is missing, but this library existed before (" + evidence + "). It was not replaced by an empty one. "
                    + "Restore it from a verified backup on the Recovery page, or accept starting an empty library there.");
                return;
            }

            if (damage?.AcceptedUtc is null)
            {
                DatabaseCheckLevel? deep = damage is not null ? damage.Level : unclean ? DatabaseCheckLevel.Quick : null;
                var probe = await Task.Run(() => DatabaseProbe.Probe(_factory.DatabasePath, deep, cancellationToken), cancellationToken).ConfigureAwait(false);

                // Right after a crash or kill, Windows or an antivirus may still hold the files for a moment: retry transient
                // read errors briefly (5 retries with 0.2 + 0.4 + 0.8 + 1.6 + 3.2 s pauses, ≈ 6 s in total) instead of refusing
                // the library. Persistent errors stay failures: after the last retry the library stays closed (it is never
                // replaced by a new, empty one), and the message carries SQLite's primary and extended error codes.
                for (var attempt = 1; probe.Transient && attempt <= 5; attempt++)
                {
                    _logger.LogWarning("The library database could not be read yet (attempt {Attempt}): {Finding}; retrying", attempt, probe.Findings.Count > 0 ? probe.Findings[0] : null);
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * (1 << attempt)), cancellationToken).ConfigureAwait(false);
                    probe = await Task.Run(() => DatabaseProbe.Probe(_factory.DatabasePath, deep, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
                if (probe.Kind == DatabaseFailureKind.Damaged)
                {
                    TryMark(() => LibraryMarkers.WriteDamage(_paths, new DatabaseDamageRecord(damage?.DetectedUtc ?? _clock.UtcNow, damage?.Source ?? "startup", deep ?? DatabaseCheckLevel.Quick, probe.Findings)));
                    Fail(DatabaseFailureKind.Damaged,
                        "The library database is damaged and was not opened, so nothing can make the damage worse. Restore it from a verified backup on the Recovery page; the damaged file is kept unchanged. "
                        + "Details: " + string.Join(" ", probe.Findings.Take(3)));
                    return;
                }

                if (probe.Kind == DatabaseFailureKind.Storage)
                {
                    Fail(DatabaseFailureKind.Storage, string.Join(" ", probe.Findings));
                    return;
                }

                if (damage is not null)
                {
                    _logger.LogWarning("Damage recorded on {Detected} ({Source}) was not confirmed by a {Level} check at start-up; the record is cleared",
                        damage.DetectedUtc, damage.Source, deep);
                    TryMark(() => LibraryMarkers.DeleteDamage(_paths));
                }
            }

            if (unclean)
            {
                _logger.LogWarning("The previous ArchiveX session did not close the library cleanly; the database passed its start-up check");
            }

            var result = await Task.Run(() => _runner.Run(_migrations), cancellationToken).ConfigureAwait(false);
            SchemaVersion = result.ToVersion;
            FailureReason = null;
            FailureKind = DatabaseFailureKind.None;
            State = DatabaseState.Ready;
            if (damage is { Source: "missing", AcceptedUtc: not null })
            {
                // CHECK2-035: the user chose to start an empty library; it now exists, so the start-up checks apply to it again.
                TryMark(() => LibraryMarkers.DeleteDamage(_paths));
            }

            TryMark(() => LibraryMarkers.WriteSessionMarker(_paths, _clock.UtcNow, null));
            _logger.LogInformation("Library database ready at schema version {Version}", SchemaVersion);
        }
        catch (DatabaseSchemaException ex)
        {
            Fail(DatabaseFailureKind.Schema, ex.Message, ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            TryMark(() => LibraryMarkers.WriteDamage(_paths, new DatabaseDamageRecord(_clock.UtcNow, "startup", DatabaseCheckLevel.Quick, [ex.Message])));
            Fail(DatabaseFailureKind.Damaged, "The library database is damaged and was not opened: " + ex.Message, ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 13)
        {
            Fail(DatabaseFailureKind.Storage, "The library database could not be opened because its drive is full. Free some space and restart ArchiveX; nothing was changed.", ex);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            Fail(DatabaseFailureKind.Storage, ex.Message, ex);
        }
        finally
        {
            _initGate.Release();
        }
    }

    public void MarkSessionClosed()
    {
        if (State == DatabaseState.Ready)
        {
            LibraryMarkers.DeleteSessionMarker(_paths);
        }
    }

    /// <summary>The markers only steer the next start-up check; failing to write one must never fail the library.</summary>
    private void TryMark(Action write)
    {
        try
        {
            write();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "A library marker file could not be written");
        }
    }

    /// <summary>Why the missing (or empty) database file is not a new library, or null when it is one.</summary>
    private string? LibraryExistedButDatabaseIsMissing()
    {
        var info = new FileInfo(_factory.DatabasePath);
        if (info.Exists && info.Length > 0)
        {
            return null;
        }

        if (File.Exists(Path.Combine(_paths.Root, Versioning.JsonDataVersionMarkerStore.FileName)))
        {
            return "a data-version marker is present";
        }

        try
        {
            if (Directory.Exists(_paths.DatabaseBackupsDirectory) && Directory.EnumerateFiles(_paths.DatabaseBackupsDirectory, "*.db").Any())
            {
                return "database backups are present";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "the backups folder could not be read";
        }

        return null;
    }

    private void Fail(DatabaseFailureKind kind, string reason, Exception? ex = null)
    {
        State = DatabaseState.Failed;
        FailureKind = kind;
        FailureReason = reason;
        _logger.LogError(ex, "Library database could not be initialized ({Kind}): {Reason}", kind, reason);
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
                var partial = DatabaseBackup.WritePartial(connection, destinationPath, null, null, null, cancellationToken);
                DatabaseBackup.Publish(partial, destinationPath, null);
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
