using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Database checks (quick/full), verified backups, staged restore, retention and damage handling. Checks open their own
/// connection and work even when the library failed to initialize (that is when they matter most). Nothing here modifies the
/// live database except recording results — and not even that when a check finds physical damage (Phase 10). Restores are
/// applied by <see cref="DatabaseRestorer"/> at the next start.
/// </summary>
public sealed class DatabaseHealthService : IDatabaseHealth, IDisposable
{
    internal const string RetentionKey = "backup.retention.keep_newest";
    private const int MaxRowsPerCheck = 100;

    private readonly SqliteConnectionFactory _factory;
    private readonly ILibraryDatabase _database;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly IActivityLog _activity;
    private readonly ILogger<DatabaseHealthService> _logger;
    private readonly IReadOnlyList<Migration> _migrations;
    private readonly string? _appVersion;
    private readonly BackupStore _store;
    private readonly SemaphoreSlim _backupGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _damagedInSession = new(StringComparer.OrdinalIgnoreCase);

    public DatabaseHealthService(SqliteConnectionFactory factory, ILibraryDatabase database, IAppPaths paths, IClock clock, IActivityLog activity, ILogger<DatabaseHealthService> logger,
        ApplicationInfo? application = null, Application.Sources.IStorageInspector? storage = null)
        : this(factory, database, paths, clock, activity, logger, EmbeddedMigrations.All, application?.Version)
    {
        _storage = storage;
    }

    /// <summary>Phase 15: bounded reachability checks of referenced folders (a silent share cannot stall the restore comparison).</summary>
    private readonly Application.Sources.IStorageInspector? _storage;

    internal DatabaseHealthService(SqliteConnectionFactory factory, ILibraryDatabase database, IAppPaths paths, IClock clock, IActivityLog activity, ILogger<DatabaseHealthService> logger, IReadOnlyList<Migration> migrations, string? appVersion = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
        _appVersion = appVersion;
        _store = new BackupStore(paths, migrations.Count);
    }

    public void Dispose() => _backupGate.Dispose();

    /// <summary>Test seam for backup failure injection.</summary>
    internal BackupHooks? BackupHooks { get; set; }

    private int SupportedSchema => _migrations.Count;

    public async Task<DatabaseCheckReport> CheckAsync(DatabaseCheckLevel level, Guid? jobId = null, CancellationToken cancellationToken = default)
    {
        var report = await Task.Run(() => Check(level, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (report.IndicatesPhysicalDamage)
        {
            // Phase 10: a damaged file is not written to — not even to record the result. The record lives next to it, and the
            // next start re-checks before opening the database.
            RecordDamage(new DatabaseDamageRecord(_clock.UtcNow, "check", level,
                report.Findings.Where(f => f.Severity == HealthStatus.Error).Select(f => $"{f.Check}: {f.Message}").ToArray()));
            return report;
        }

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

    public async Task<BackupValidation> CreateVerifiedBackupAsync(string reason, IProgress<BackupProgress>? progress, CancellationToken cancellationToken)
    {
        var safeReason = new string((reason ?? "manual").Where(char.IsAsciiLetterOrDigit).Take(24).ToArray()).ToLowerInvariant();
        if (safeReason.Length == 0)
        {
            safeReason = "manual";
        }

        BackupValidation validation;
        await _backupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            validation = await Task.Run(() => CreateBackup(safeReason, progress, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Database backup cancelled; the partial copy was removed");
            await TryRecordActivityAsync(new NewActivity(ActivityCategory.Database, ActivityResult.Cancelled, "database.backup.cancelled",
                "Database backup cancelled. No backup was created.")).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            _logger.LogError(ex, "Database backup failed; no backup was created");
            await TryRecordActivityAsync(new NewActivity(ActivityCategory.Database, ActivityResult.Failed, "database.backup.failed",
                "Database backup failed: " + ex.Message + " No backup was created.")
            {
                Arguments = [ex.Message],
            }).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _backupGate.Release();
        }

        await RecordAsync(IntegrityTargets.Backup, validation.IsRestorable ? HealthStatus.Healthy : HealthStatus.Error,
            JsonSerializer.Serialize(validation with { Path = Path.GetFileName(validation.Path) }, JobJson.Options), null).ConfigureAwait(false);
        await TryRecordActivityAsync(new NewActivity(ActivityCategory.Database,
            validation.IsRestorable ? ActivityResult.Succeeded : ActivityResult.Failed, validation.IsRestorable ? "database.backup.created" : "database.backup.invalid",
            validation.IsRestorable
                ? $"Database backup created and verified: {Path.GetFileName(validation.Path)}"
                : $"Database backup failed verification and was discarded: {string.Join("; ", validation.Problems)}")
        {
            Arguments = [Path.GetFileName(validation.Path)],
            ErrorDetails = validation.IsRestorable ? null : string.Join("\n", validation.Problems.Take(10)),
        }).ConfigureAwait(false);
        return validation;
    }

    private BackupValidation CreateBackup(string reason, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(_paths.DatabaseBackupsDirectory);
        RemoveStalePartials(); // under the gate: no backup of this process is in progress, so any partial is left from a kill

        var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var path = MigrationRunner.UniquePath(Path.Combine(_paths.DatabaseBackupsDirectory, $"archivex-v{_database.SchemaVersion}-{reason}-{stamp}.db"));
        string partial;
        using (var connection = _factory.Open())
        {
            partial = DatabaseBackup.WritePartial(connection, path, _paths.Root, progress, BackupHooks, ct);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress(BackupStage.Validating, 0, 0));
            var validation = Validate(partial, ct);
            if (!validation.IsRestorable)
            {
                // A copy that does not validate is not a backup: never published, never offered.
                DatabaseBackup.Discard(partial, _paths.Root);
                _logger.LogError("A new database backup failed validation and was discarded: {Problems}", string.Join("; ", validation.Problems));
                return validation with { Path = path };
            }

            ct.ThrowIfCancellationRequested();
            DatabaseBackup.Publish(partial, path, _paths.Root);
            _store.WriteManifest(path, new BackupManifest
            {
                Sha256 = validation.Sha256,
                SizeBytes = validation.SizeBytes,
                SchemaVersion = validation.SchemaVersion,
                AppVersion = _appVersion,
                Origin = BackupStore.OriginOf(reason),
                CreatedUtc = _clock.UtcNow,
                VerifiedUtc = validation.ValidatedUtc,
                Items = validation.Items,
                Blobs = validation.Blobs,
                Locations = validation.Locations,
                Collections = validation.Collections,
                Tags = validation.Tags,
            });
            _logger.LogInformation("Database backup written and verified: {File}", Path.GetFileName(path));
            return validation with { Path = path };
        }
        catch
        {
            DatabaseBackup.Discard(partial, _paths.Root);
            throw;
        }
    }

    private void RemoveStalePartials()
    {
        foreach (var stale in _store.FindPartials())
        {
            try
            {
                if (_store.DeletePartial(stale.FullName))
                {
                    _logger.LogInformation("Removed {File} left by an interrupted backup", stale.Name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove {File} left by an interrupted backup", stale.Name);
            }
        }
    }

    public IReadOnlyList<BackupInfo> ListBackups() => _store.List(_damagedInSession.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));

    public Task<BackupValidation> ValidateBackupAsync(string backupPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        return Task.Run(() => ValidateAndRecord(Path.GetFullPath(backupPath), cancellationToken), cancellationToken);
    }

    private BackupValidation ValidateAndRecord(string path, CancellationToken ct)
    {
        var validation = Validate(path, ct);
        if (validation.IsRestorable)
        {
            _damagedInSession.TryRemove(path, out _);
            var manifest = BackupStore.ReadManifest(path);
            if (manifest is not null && manifest.VerifiedUtc is null && string.Equals(manifest.Sha256, validation.Sha256, StringComparison.Ordinal)
                && IsInBackupsFolder(path))
            {
                // A pre-migration backup that now passed validation: record it (same bytes as described).
                TryWriteManifest(path, manifest with
                {
                    VerifiedUtc = validation.ValidatedUtc,
                    Items = validation.Items,
                    Blobs = validation.Blobs,
                    Locations = validation.Locations,
                    Collections = validation.Collections,
                    Tags = validation.Tags,
                });
            }
        }
        else
        {
            _damagedInSession[path] = 0;
        }

        _logger.LogInformation("Backup {File} validated: {Result}", Path.GetFileName(path), validation.IsRestorable ? "restorable" : "not restorable");
        return validation;
    }

    public async Task<RestorePreview> PreviewRestoreAsync(string backupPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);
        var full = Path.GetFullPath(backupPath);
        var validation = await ValidateBackupAsync(full, cancellationToken).ConfigureAwait(false);
        return await Task.Run(
            () =>
            {
                var notes = new List<string>();
                var manifest = BackupStore.ReadManifest(full);
                if (manifest is null)
                {
                    notes.Add("restore.no-manifest");
                }
                else if (manifest.AppVersion is { } written && _appVersion is { } running
                    && Application.Versioning.AppVersion.TryParse(written, out var w) && Application.Versioning.AppVersion.TryParse(running, out var r) && w.CompareTo(r) > 0)
                {
                    notes.Add("restore.newer-app");
                }

                if (validation.SchemaVersion > 0 && validation.SchemaVersion < SupportedSchema)
                {
                    notes.Add("restore.older-schema");
                }

                CatalogCounts? current = null;
                if (_database.State == DatabaseState.Ready)
                {
                    try
                    {
                        using var connection = _factory.Open();
                        current = Counts(connection);
                    }
                    catch (SqliteException ex)
                    {
                        _logger.LogWarning(ex, "The current catalog could not be counted for the restore preview");
                    }
                }

                if (current is null)
                {
                    notes.Add("restore.current-unavailable");
                }
                else
                {
                    if (validation.Items < current.Items)
                    {
                        notes.Add("restore.fewer-items");
                    }

                    if (validation.Blobs < current.Blobs)
                    {
                        notes.Add("restore.vault-unregistered");
                    }
                }

                return new RestorePreview(validation, manifest, current, _database.SchemaVersion, SupportedSchema, notes);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScheduledRestore> ScheduleRestoreAsync(BackupValidation validation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validation);
        if (!validation.IsRestorable)
        {
            throw new InvalidOperationException("Only a backup that passed validation can be restored.");
        }

        if (validation.SchemaVersion > SupportedSchema)
        {
            throw new InvalidOperationException("The backup uses a newer schema than this ArchiveX supports.");
        }

        var full = Path.GetFullPath(validation.Path);
        if (!IsInBackupsFolder(full) || _store.FolderIsLink)
        {
            throw new InvalidOperationException("Only backups inside the ArchiveX backups folder (a real folder, not a link) can be restored.");
        }

        var current = await Task.Run(() => Sha256Of(full), cancellationToken).ConfigureAwait(false);
        if (!string.Equals(current, validation.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The backup changed after it was validated. Validate it again.");
        }

        // Phase 10: a restorable copy of what is being replaced, in the same inventory (the move to library\preserved at the
        // restart keeps the exact files as well). Not required: a damaged or unavailable current database cannot be backed up.
        string? safety = null;
        if (_database.State == DatabaseState.Ready)
        {
            try
            {
                var backup = await CreateVerifiedBackupAsync("before-restore", null, cancellationToken).ConfigureAwait(false);
                safety = backup.IsRestorable ? Path.GetFileName(backup.Path) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                _logger.LogWarning(ex, "No safety backup could be written before scheduling the restore; the current database will still be preserved");
            }
        }

        var scheduled = new ScheduledRestore(full, validation.Sha256, _clock.UtcNow) { SafetyBackupFileName = safety };
        DatabaseRestorer.WriteMarker(_paths, scheduled);
        _logger.LogWarning("Database restore from {Backup} scheduled for the next start (safety backup: {Safety})", Path.GetFileName(full), safety ?? "none");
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

    public Task<CatalogStorageReport> CheckCatalogAgainstStorageAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => CheckStorage(cancellationToken), cancellationToken);

    public async Task<CatalogStorageReport?> VerifyRestoredCatalogAsync(CancellationToken cancellationToken = default)
    {
        var outcome = DatabaseRestorer.ReadOutcome(_paths);
        if (outcome is not { Succeeded: true } || outcome.Verification is not null || _database.State != DatabaseState.Ready)
        {
            return outcome?.Verification;
        }

        var report = await CheckCatalogAgainstStorageAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DatabaseRestorer.WriteOutcome(_paths, outcome with { Verification = report });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The restore verification could not be saved");
        }

        var result = !report.DatabaseHealthy ? ActivityResult.Failed : report.HasUnrecoverableLoss || report.SourcesUnreachable > 0 ? ActivityResult.Warning : ActivityResult.Succeeded;
        _logger.LogInformation("Restored catalog verified: healthy {Healthy}, {Missing} of {Blobs} blob(s) missing, {Unreachable} of {Sources} folder(s) unreachable",
            report.DatabaseHealthy, report.BlobsMissing, report.Blobs, report.SourcesUnreachable, report.Sources);
        await TryRecordActivityAsync(new NewActivity(ActivityCategory.Recovery, result, "recovery.restore.verified",
            $"Restored catalog checked: {report.Items} item(s); {report.BlobsMissing} of {report.Blobs} vault file(s) missing; {report.ReferencedInUnreachableSources} referenced file(s) in {report.SourcesUnreachable} folder(s) not reachable now (not changed).")
        {
            Arguments =
            [
                report.Items.ToString(CultureInfo.InvariantCulture),
                report.BlobsMissing.ToString(CultureInfo.InvariantCulture),
                report.Blobs.ToString(CultureInfo.InvariantCulture),
                report.ReferencedInUnreachableSources.ToString(CultureInfo.InvariantCulture),
                report.SourcesUnreachable.ToString(CultureInfo.InvariantCulture),
            ],
        }).ConfigureAwait(false);
        return report;
    }

    private CatalogStorageReport CheckStorage(CancellationToken ct)
    {
        if (_database.State != DatabaseState.Ready)
        {
            throw new InvalidOperationException("The library database is not available" + (_database.FailureReason is { } r ? ": " + r : "."));
        }

        using var connection = _factory.Open();
        var problems = new List<string>();
        var quick = new List<string>();
        RunLines(connection, $"PRAGMA quick_check({MaxRowsPerCheck})", line =>
        {
            if (!string.Equals(line, "ok", StringComparison.Ordinal))
            {
                quick.Add(line);
            }
        });
        problems.AddRange(quick.Take(10).Select(q => "quick_check: " + q));
        using (var fk = connection.Command(null, "PRAGMA foreign_key_check"))
        using (var reader = fk.ExecuteReader())
        {
            var n = 0;
            while (reader.Read())
            {
                if (n++ < 10)
                {
                    problems.Add($"foreign_key_check: {reader.GetString(0)} references a missing row in {reader.GetString(2)}");
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        var items = connection.Scalar<long>(null, "SELECT count(*) FROM LibraryItems");
        var vaultRoot = LibrarySettings.VaultRoot(connection, null, _paths);
        var vaultReachable = Directory.Exists(vaultRoot);
        long blobs = 0, missing = 0;
        var sample = new List<string>();
        var after = string.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = new List<string>();
            using (var command = connection.Command(null, "SELECT hash FROM ManagedBlobs WHERE hash > $after ORDER BY hash LIMIT 1000", ("$after", after)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    page.Add(reader.GetString(0));
                }
            }

            if (page.Count == 0)
            {
                break;
            }

            after = page[^1];
            foreach (var hash in page)
            {
                blobs++;
                if (!vaultReachable || !ContentHash.TryParse(hash, out var parsed))
                {
                    continue;
                }

                // Presence only, at the canonical content address (a stored relative path is not trusted for the lookup).
                if (!File.Exists(Path.Combine(vaultRoot, ManagedBlob.RelativePathFor(parsed))))
                {
                    missing++;
                    if (sample.Count < 20)
                    {
                        sample.Add(hash);
                    }
                }
            }
        }

        long sources = 0, unreachable = 0, inUnreachable = 0;
        var roots = new List<(string Id, string Root)>();
        using (var command = connection.Command(null, "SELECT id, root_path FROM Sources WHERE storage_state <> 7 ORDER BY id"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                roots.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, root) in roots)
        {
            sources++;
            var reachable = _storage is null ? Directory.Exists(root) : _storage.ProbeAsync(root, ct).GetAwaiter().GetResult().IsReachable;
            if (!reachable)
            {
                unreachable++;
                inUnreachable += connection.Scalar<long>(null, "SELECT count(*) FROM FileLocations WHERE +source_id = $s AND kind = 2", ("$s", id));
            }
        }

        return new CatalogStorageReport(problems.Count == 0, problems, items, blobs, missing, vaultReachable, sources, unreachable, inUnreachable, sample, _clock.UtcNow);
    }

    public BackupRetentionPolicy GetRetentionPolicy()
    {
        if (_database.State != DatabaseState.Ready)
        {
            return BackupRetentionPolicy.KeepAll;
        }

        try
        {
            using var connection = _factory.Open();
            return int.TryParse(LibrarySettings.Get(connection, null, RetentionKey), NumberStyles.None, CultureInfo.InvariantCulture, out var keep) && keep is >= 1 and <= 100
                ? new BackupRetentionPolicy(keep)
                : BackupRetentionPolicy.KeepAll;
        }
        catch (SqliteException ex)
        {
            _logger.LogWarning(ex, "The backup retention setting could not be read; keeping every backup");
            return BackupRetentionPolicy.KeepAll;
        }
    }

    public Task SetRetentionPolicyAsync(BackupRetentionPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.KeepNewest is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(policy), "Keep between 1 and 100 backups, or 0 to keep every backup.");
        }

        return Task.Run(
            () =>
            {
                using var connection = _factory.Open();
                using var transaction = connection.BeginTransaction(deferred: false);
                LibrarySettings.Set(connection, transaction, RetentionKey, policy.IsEnabled ? policy.KeepNewest.ToString(CultureInfo.InvariantCulture) : null);
                transaction.Commit();
                _logger.LogInformation("Backup retention set to {Keep}", policy.IsEnabled ? policy.KeepNewest.ToString(CultureInfo.InvariantCulture) : "keep all");
            },
            cancellationToken);
    }

    public Task<RetentionPlan> PlanRetentionAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => BackupStore.Plan(ListBackups(), GetRetentionPolicy(), GetScheduledRestore()?.BackupPath), cancellationToken);

    public async Task<RetentionResult> ApplyRetentionAsync(RetentionPlan confirmed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        if (confirmed.ToDelete.Count == 0)
        {
            return new RetentionResult(0, 0, []);
        }

        await _backupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        RetentionResult result;
        try
        {
            result = await Task.Run(() => ApplyRetention(confirmed, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _backupGate.Release();
        }

        await TryRecordActivityAsync(new NewActivity(ActivityCategory.Database, result.Failed.Count == 0 ? ActivityResult.Succeeded : ActivityResult.Warning,
            "database.backup.retention", $"Backup retention removed {result.Deleted} old backup(s) ({result.BytesFreed} bytes); {result.Failed.Count} kept.")
        {
            Arguments = [result.Deleted.ToString(CultureInfo.InvariantCulture), result.BytesFreed.ToString(CultureInfo.InvariantCulture), result.Failed.Count.ToString(CultureInfo.InvariantCulture)],
            ErrorDetails = result.Failed.Count == 0 ? null : string.Join("\n", result.Failed.Take(20)),
        }).ConfigureAwait(false);
        return result;
    }

    private RetentionResult ApplyRetention(RetentionPlan confirmed, CancellationToken ct)
    {
        // Re-plan now: only files that are still proposed AND confirmed go. The protected backup must still validate (bytes as
        // in its manifest, integrity, history) — otherwise nothing is deleted, so at least one known-good backup always remains.
        var fresh = BackupStore.Plan(ListBackups(), GetRetentionPolicy(), GetScheduledRestore()?.BackupPath);
        var all = confirmed.ToDelete.Select(b => b.FileName).ToArray();
        var protectedBackup = ListBackups().FirstOrDefault(b => b.IsLatestVerified);
        if (protectedBackup is null || fresh.ProtectedFileName is null
            || !string.Equals(fresh.ProtectedFileName, confirmed.ProtectedFileName, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning("Backup retention not applied: the protected backup changed since the plan was made");
            return new RetentionResult(0, 0, all);
        }

        var check = Validate(protectedBackup.Path, ct);
        if (!check.IsRestorable || !string.Equals(check.Sha256, protectedBackup.Manifest?.Sha256, StringComparison.Ordinal))
        {
            _damagedInSession[protectedBackup.Path] = 0;
            _logger.LogError("Backup retention not applied: the newest verified backup {File} no longer validates", protectedBackup.FileName);
            return new RetentionResult(0, 0, all);
        }

        var deletable = fresh.ToDelete.ToDictionary(b => b.FileName, StringComparer.OrdinalIgnoreCase);
        var deleted = 0;
        long freed = 0;
        var failed = new List<string>();
        foreach (var backup in confirmed.ToDelete)
        {
            ct.ThrowIfCancellationRequested();
            if (!deletable.TryGetValue(backup.FileName, out var current) || current.SizeBytes != backup.SizeBytes)
            {
                failed.Add(backup.FileName);
                continue;
            }

            try
            {
                if (_store.Delete(current) && !File.Exists(current.Path))
                {
                    deleted++;
                    freed += current.SizeBytes;
                    _logger.LogInformation("Retention removed backup {File}", current.FileName);
                }
                else
                {
                    failed.Add(backup.FileName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Retention could not remove backup {File}", current.FileName);
                failed.Add(backup.FileName);
            }
        }

        return new RetentionResult(deleted, freed, failed);
    }

    public DatabaseDamageRecord? GetDamageRecord() => LibraryMarkers.ReadDamage(_paths);

    public Task<string> AcceptDamagedDatabaseAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            () =>
            {
                var record = LibraryMarkers.ReadDamage(_paths) ?? throw new InvalidOperationException("No damage is recorded for the library database.");
                if (_database.State == DatabaseState.Ready && record.AcceptedUtc is not null)
                {
                    return record.PreservedCopy ?? string.Empty;
                }

                // A copy of exactly the damaged files first (forensics, and a way back if continuing makes things worse).
                var stamp = _clock.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                var library = DatabaseRestorer.LibraryDirectory(_paths);
                var name = "damaged-" + stamp;
                for (var i = 1; Directory.Exists(Path.Combine(library, "preserved", name)); i++)
                {
                    name = "damaged-" + stamp + "-" + i.ToString(CultureInfo.InvariantCulture);
                }

                var (anchor, relative) = DatabaseRestorer.Anchor(_paths, library);
                SqliteConnection.ClearAllPools();
                using (var keep = OwnedDirectory.Open(anchor, Path.Combine(relative, "preserved", name)))
                {
                    var db = Path.GetFullPath(_paths.DatabaseFile);
                    foreach (var file in new[] { db, db + "-wal", db + "-shm" }.Where(File.Exists))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
                        using var output = keep.CreateNew(Path.GetFileName(file), bufferSize: 1024 * 1024);
                        input.CopyTo(output, 1024 * 1024);
                        output.Flush(flushToDisk: true);
                    }
                }

                var preserved = Path.Combine(library, "preserved", name);
                LibraryMarkers.WriteDamage(_paths, record with { AcceptedUtc = _clock.UtcNow, PreservedCopy = preserved });
                _logger.LogWarning("The user chose to keep using the damaged library database; a copy was preserved in {Preserved}", preserved);
                return preserved;
            },
            cancellationToken);

    private void RecordDamage(DatabaseDamageRecord record)
    {
        try
        {
            var existing = LibraryMarkers.ReadDamage(_paths);
            if (existing?.AcceptedUtc is not null)
            {
                return; // the user already decided to keep using it; the check result is still returned and shown
            }

            LibraryMarkers.WriteDamage(_paths, existing is null ? record : existing with { Findings = record.Findings, Level = record.Level });
            _logger.LogError("Database damage detected by a {Level} check; it will be re-checked before the database is opened at the next start: {Findings}",
                record.Level, string.Join(" | ", record.Findings.Take(3)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Database damage was detected but could not be recorded");
        }
    }

    internal static string Sha256Of(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private bool IsInBackupsFolder(string fullPath) =>
        PathPolicy.IsWithin(_paths.DatabaseBackupsDirectory, fullPath, allowEqual: false)
        && string.Equals(Path.GetDirectoryName(fullPath), Path.GetFullPath(_paths.DatabaseBackupsDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    private void TryWriteManifest(string path, BackupManifest manifest)
    {
        try
        {
            _store.WriteManifest(path, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The manifest of {File} could not be updated", Path.GetFileName(path));
        }
    }

    private static string Target(DatabaseCheckLevel level) => level == DatabaseCheckLevel.Full ? IntegrityTargets.DatabaseFull : IntegrityTargets.DatabaseQuick;

    private DatabaseCheckReport Check(DatabaseCheckLevel level, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var findings = new List<DatabaseFinding>();
        var schemaVersion = 0;
        try
        {
            // Phase 10: a database that is not open for normal use (damaged, refused) is inspected without any chance of a write.
            var inspectOnly = _database.State != DatabaseState.Ready;
            using var connection = inspectOnly ? DatabaseProbe.OpenForInspection(_factory.DatabasePath) : _factory.Open();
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
                FullChecks(connection, findings, includeSearchIndexCommand: !inspectOnly);
            }
        }
        catch (SqliteException ex)
        {
            // SQLITE_CORRUPT (11) / SQLITE_NOTADB (26): the file itself is damaged. Other errors (busy, I/O) are not damage.
            findings.Add(new(ex.SqliteErrorCode is 11 or 26 ? "open" : "io", HealthStatus.Error, $"SQLite error {ex.SqliteErrorCode}: {ex.Message}"));
        }

        var status = findings.Count == 0 ? HealthStatus.Healthy
            : findings.Any(f => f.Severity == HealthStatus.Error) ? HealthStatus.Error : HealthStatus.Warning;
        var report = new DatabaseCheckReport(level, status, findings, schemaVersion, _migrations.Count,
            FileLength(_factory.DatabasePath), FileLength(_factory.DatabasePath + "-wal"), watch.ElapsedMilliseconds, _clock.UtcNow);
        _logger.LogInformation("Database {Level} check: {Status}, {Findings} finding(s), {Elapsed} ms", level, status, findings.Count, watch.ElapsedMilliseconds);
        return report;
    }

    private static void FullChecks(SqliteConnection connection, List<DatabaseFinding> findings, bool includeSearchIndexCommand)
    {
        // The FTS5 integrity command is issued as a (rolled back) write, so it is skipped on a read-only inspection.
        if (includeSearchIndexCommand)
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
        }

        var unindexed = connection.Scalar<long>(null,
            "SELECT count(*) FROM LibraryItems i WHERE NOT EXISTS (SELECT 1 FROM IndexDocuments d WHERE d.item_id = i.id)");
        if (unindexed > 0)
        {
            findings.Add(new("search_index", HealthStatus.Warning, $"{unindexed} item(s) are missing from the search index (rebuild it from the Integrity Center)."));
        }

        // Phase 12: the name trigram table must hold one row per search document once it is marked complete, and a rebuild
        // that started must have finished (otherwise full-text results are incomplete).
        if (LibrarySettings.Get(connection, null, SearchIndexWriter.RebuildStateKey) is not null)
        {
            findings.Add(new("search_index", HealthStatus.Warning, "A search index rebuild did not finish; full-text results are incomplete until it completes."));
        }
        else if (SearchIndexWriter.TrigramReady(connection, null))
        {
            var documents = connection.Scalar<long>(null, "SELECT count(*) FROM IndexDocuments");
            var trigrams = connection.Scalar<long>(null, "SELECT count(*) FROM ItemNameTrigram");
            if (documents != trigrams)
            {
                findings.Add(new("search_index", HealthStatus.Warning, $"The name search index has {trigrams} row(s) for {documents} item(s) (rebuild it from the Integrity Center)."));
            }
        }

        var withoutCopies = connection.Scalar<long>(null,
            "SELECT count(*) FROM LibraryItems i WHERE NOT EXISTS (SELECT 1 FROM FileLocations l WHERE l.item_id = i.id)");

        // Phase 16: metadata imported from another device has no copy here by design (its file is on that device).
        var imported = connection.Scalar<long>(null, Catalog.SqliteSyncCatalog.PlaceholderCountSql);
        if (withoutCopies - imported > 0)
        {
            findings.Add(new("locations", HealthStatus.Warning, $"{withoutCopies - imported} item(s) have no recorded physical copy."));
        }

        if (imported > 0)
        {
            findings.Add(new("locations", HealthStatus.Healthy, $"{imported} item(s) imported from another device are metadata only (no copy on this PC)."));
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
        else if (SafeFileSystem.Inspect(path).IsReparsePoint)
        {
            problems.Add("The backup is a link, not a file. It is not read.");
        }
        else
        {
            size = new FileInfo(path).Length;
            sha = Sha256Of(path);
            ct.ThrowIfCancellationRequested();
            if (BackupStore.ReadManifest(path) is { } manifest
                && (manifest.SizeBytes != size || !string.Equals(manifest.Sha256, sha, StringComparison.Ordinal)))
            {
                problems.Add("The backup no longer matches the description written when it was created (it was changed or damaged).");
            }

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
                    var counts = Counts(connection);
                    (items, blobs, locations, collections, tags) = (counts.Items, counts.Blobs, counts.Locations, counts.Collections, counts.Tags);
                    using var fk = connection.Command(null, "PRAGMA foreign_key_check");
                    using var reader = fk.ExecuteReader();
                    if (reader.Read())
                    {
                        problems.Add($"foreign_key_check: {reader.GetString(0)} references a missing row in {reader.GetString(2)}.");
                    }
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

    private static CatalogCounts Counts(SqliteConnection connection) =>
        new(Count(connection, "LibraryItems"), Count(connection, "ManagedBlobs"), Count(connection, "FileLocations"), Count(connection, "Collections"), Count(connection, "Tags"));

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
            _logger.LogWarning(ex, "Could not record the {Target} result (the database may be damaged or full)", target);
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
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "Could not record activity {Kind}", activity.Kind);
        }
    }
}
