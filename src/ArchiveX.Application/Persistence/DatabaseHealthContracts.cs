using ArchiveX.Domain.Integrity;

namespace ArchiveX.Application.Persistence;

public enum DatabaseCheckLevel
{
    /// <summary><c>PRAGMA quick_check</c>, foreign keys, schema version and migration checksums. Seconds on large libraries.</summary>
    Quick = 0,

    /// <summary><c>PRAGMA integrity_check</c> (verifies every index), plus the quick checks and the search index.</summary>
    Full = 1,
}

/// <summary>One observation of a database check. <see cref="Check"/> is a stable identifier, <see cref="Message"/> is English.</summary>
public sealed record DatabaseFinding(string Check, HealthStatus Severity, string Message);

public sealed record DatabaseCheckReport(
    DatabaseCheckLevel Level,
    HealthStatus Status,
    IReadOnlyList<DatabaseFinding> Findings,
    int SchemaVersion,
    int SupportedSchemaVersion,
    long DatabaseBytes,
    long WalBytes,
    long DurationMs,
    DateTimeOffset CheckedUtc);

public sealed record BackupInfo(string Path, string FileName, long SizeBytes, DateTimeOffset LastWriteUtc);

/// <summary>Result of opening a backup read-only and verifying it. Only <see cref="IsRestorable"/> backups may be restored.</summary>
public sealed record BackupValidation(
    string Path,
    bool IsRestorable,
    int SchemaVersion,
    IReadOnlyList<string> Problems,
    long Items,
    long Blobs,
    long Locations,
    long Collections,
    long Tags,
    string Sha256,
    long SizeBytes,
    DateTimeOffset ValidatedUtc);

/// <summary>A restore the user confirmed; applied at the next start, before the database is opened.</summary>
public sealed record ScheduledRestore(string BackupPath, string BackupSha256, DateTimeOffset ScheduledUtc);

/// <summary>What happened to the last scheduled restore (written at start-up, shown once and recorded as activity).</summary>
public sealed record RestoreOutcome(bool Succeeded, string BackupFileName, string? PreservedDirectory, string Message, DateTimeOffset AppliedUtc);

/// <summary>Database diagnostics, verified backups and staged (never automatic) restore.</summary>
public interface IDatabaseHealth
{
    /// <summary>Runs the checks on a separate connection (never the UI thread) and records the result in <c>IntegrityChecks</c>.</summary>
    Task<DatabaseCheckReport> CheckAsync(DatabaseCheckLevel level, Guid? jobId = null, CancellationToken cancellationToken = default);

    /// <summary>The most recent recorded report of this level, or null when never checked.</summary>
    Task<DatabaseCheckReport?> GetLastReportAsync(DatabaseCheckLevel level, CancellationToken cancellationToken = default);

    /// <summary>Writes an online backup into the backups folder (never overwriting) and validates it.</summary>
    Task<BackupValidation> CreateVerifiedBackupAsync(string reason, CancellationToken cancellationToken = default);

    IReadOnlyList<BackupInfo> ListBackups();

    /// <summary>Opens the backup read-only: integrity check, ArchiveX migration history, schema version, row counts.</summary>
    Task<BackupValidation> ValidateBackupAsync(string backupPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Schedules a restore after the user confirmed it. Refused unless <paramref name="validation"/> says the backup is
    /// restorable and the file still has the validated SHA-256. The live database is not touched now.
    /// </summary>
    Task<ScheduledRestore> ScheduleRestoreAsync(BackupValidation validation, CancellationToken cancellationToken = default);

    ScheduledRestore? GetScheduledRestore();

    bool CancelScheduledRestore();

    /// <summary>The outcome of a restore applied at this start, if any.</summary>
    RestoreOutcome? GetLastRestoreOutcome();
}
