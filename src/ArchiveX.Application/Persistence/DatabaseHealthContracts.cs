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
    DateTimeOffset CheckedUtc)
{
    /// <summary>
    /// Phase 10: true when a finding means the file itself is damaged (page-level <c>quick_check</c>/<c>integrity_check</c>
    /// lines, or SQLite refusing the file as corrupt / not a database). Logical problems (foreign keys, search index) are not
    /// physical damage.
    /// </summary>
    public bool IndicatesPhysicalDamage => Findings.Any(f => f.Severity == HealthStatus.Error && f.Check is "quick_check" or "integrity_check" or "open");
}

/// <summary>Why a backup exists. Persisted in the manifest by name.</summary>
public enum BackupOrigin
{
    /// <summary>Created by the user on the Recovery page.</summary>
    Manual = 0,

    /// <summary>Written by the migration runner before upgrading the schema.</summary>
    BeforeMigration = 1,

    /// <summary>Written before the search index was rebuilt.</summary>
    BeforeIndexRebuild = 2,

    /// <summary>Safety copy of the current database written when a restore was scheduled.</summary>
    BeforeRestore = 3,

    /// <summary>Anything else, including files that have no ArchiveX manifest.</summary>
    Other = 9,
}

/// <summary>
/// Sidecar description of a catalog backup (<c>&lt;backup&gt;.db.manifest.json</c>, format 1). A catalog backup contains the
/// library database only — item records, locations, tags, collections, settings and history — and never the bytes of files in
/// the managed vault or in referenced folders (<see cref="IncludesFileContent"/> is always false).
/// </summary>
public sealed record BackupManifest
{
    public const int CurrentFormatVersion = 1;

    public const string CatalogContent = "archivex-catalog-database";

    public int FormatVersion { get; init; } = CurrentFormatVersion;

    public string Content { get; init; } = CatalogContent;

    public bool IncludesFileContent { get; init; }

    public string FileName { get; init; } = string.Empty;

    public string Sha256 { get; init; } = string.Empty;

    public long SizeBytes { get; init; }

    public int SchemaVersion { get; init; }

    public string? AppVersion { get; init; }

    public BackupOrigin Origin { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>When the backup passed validation (null: written but not validated, e.g. before a migration).</summary>
    public DateTimeOffset? VerifiedUtc { get; init; }

    public long? Items { get; init; }

    public long? Blobs { get; init; }

    public long? Locations { get; init; }

    public long? Collections { get; init; }

    public long? Tags { get; init; }
}

/// <summary>What the inventory can say about a backup without re-reading it (listing never hashes files).</summary>
public enum BackupRecordStatus
{
    /// <summary>A manifest says the backup was validated, and its size still matches.</summary>
    Verified = 0,

    /// <summary>Written by ArchiveX but never validated (e.g. before a migration), or an older backup without a manifest.</summary>
    NotVerified = 1,

    /// <summary>The file no longer matches its manifest (size changed): treat as damaged until validated again.</summary>
    Changed = 2,

    /// <summary>The manifest records a schema newer than this build supports; it cannot be restored here.</summary>
    Newer = 3,

    /// <summary>The last validation in this session failed.</summary>
    Damaged = 4,
}

/// <summary>One file in the backups folder, as listed by the inventory.</summary>
public sealed record BackupInfo(string Path, string FileName, long SizeBytes, DateTimeOffset LastWriteUtc)
{
    public BackupManifest? Manifest { get; init; }

    public BackupOrigin Origin { get; init; } = BackupOrigin.Other;

    public BackupRecordStatus Status { get; init; } = BackupRecordStatus.NotVerified;

    /// <summary>The newest verified backup: never removed by retention, offered first for restore.</summary>
    public bool IsLatestVerified { get; init; }

    /// <summary>Creation time from the manifest, else the file time.</summary>
    public DateTimeOffset CreatedUtc => Manifest?.CreatedUtc ?? LastWriteUtc;
}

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

/// <summary>Progress of creating a backup: SQLite pages copied, then validation.</summary>
public sealed record BackupProgress(BackupStage Stage, long PagesDone, long PagesTotal);

public enum BackupStage
{
    Copying = 0,
    Validating = 1,
}

/// <summary>Row counts of a catalog (current database or backup).</summary>
public sealed record CatalogCounts(long Items, long Blobs, long Locations, long Collections, long Tags);

/// <summary>
/// Everything the user should know before confirming a restore. <see cref="Notes"/> are stable codes (the UI localizes them):
/// <c>restore.older-schema</c> (the backup will be migrated after the restore), <c>restore.no-manifest</c>,
/// <c>restore.current-unavailable</c> (the current database cannot be read; it will still be preserved),
/// <c>restore.fewer-items</c> (the backup holds fewer items than the current catalog),
/// <c>restore.vault-unregistered</c> (files imported after the backup stay in the vault and are reported as unregistered),
/// <c>restore.newer-app</c> (the backup was written by a newer ArchiveX on a schema this build supports).
/// </summary>
public sealed record RestorePreview(
    BackupValidation Backup,
    BackupManifest? Manifest,
    CatalogCounts? Current,
    int CurrentSchemaVersion,
    int SupportedSchemaVersion,
    IReadOnlyList<string> Notes)
{
    public bool CanRestore => Backup.IsRestorable && Backup.SchemaVersion <= SupportedSchemaVersion;

    public bool WillMigrate => Backup.SchemaVersion < SupportedSchemaVersion;
}

/// <summary>A restore the user confirmed; applied at the next start, before the database is opened.</summary>
public sealed record ScheduledRestore(string BackupPath, string BackupSha256, DateTimeOffset ScheduledUtc)
{
    /// <summary>Phase 10: the verified safety backup of the then-current database written when the restore was scheduled.</summary>
    public string? SafetyBackupFileName { get; init; }
}

/// <summary>What happened to the last scheduled restore (written at start-up, shown once and recorded as activity).</summary>
public sealed record RestoreOutcome(bool Succeeded, string BackupFileName, string? PreservedDirectory, string Message, DateTimeOffset AppliedUtc)
{
    /// <summary>Phase 10: the restore had been interrupted (process killed mid-way) and was completed or rolled back at this start.</summary>
    public bool ResumedAfterInterruption { get; init; }

    /// <summary>
    /// Phase 10: the restore could not be resolved and the original database is not in place; the library must stay closed so
    /// that no new, empty database is created over the situation (the user follows the guidance in the message).
    /// </summary>
    public bool KeepDatabaseClosed { get; init; }

    /// <summary>Phase 10: comparison of the restored catalog with the files on disk (null until it ran).</summary>
    public CatalogStorageReport? Verification { get; init; }
}

/// <summary>
/// Phase 10: the catalog compared with storage, read-only (presence only, no hashing). Distinguishes what is recoverable from
/// what is not: blobs whose vault file is absent cannot be recovered from a catalog backup (only from a copy of the file), while
/// referenced files in folders that are not reachable now are usually only offline.
/// </summary>
public sealed record CatalogStorageReport(
    bool DatabaseHealthy,
    IReadOnlyList<string> DatabaseProblems,
    long Items,
    long Blobs,
    long BlobsMissing,
    bool VaultReachable,
    long Sources,
    long SourcesUnreachable,
    long ReferencedInUnreachableSources,
    IReadOnlyList<string> MissingBlobSample,
    DateTimeOffset CheckedUtc)
{
    public bool HasUnrecoverableLoss => BlobsMissing > 0;
}

/// <summary>Phase 10: retention keeps the newest <see cref="KeepNewest"/> ArchiveX backups; 0 = keep everything (the default).</summary>
public sealed record BackupRetentionPolicy(int KeepNewest)
{
    public static BackupRetentionPolicy KeepAll { get; } = new(0);

    public bool IsEnabled => KeepNewest > 0;
}

/// <summary>A retention proposal: exactly these files would be removed; everything else is kept, with the reason.</summary>
public sealed record RetentionPlan(IReadOnlyList<BackupInfo> ToDelete, IReadOnlyList<(BackupInfo Backup, string Reason)> Kept, string? ProtectedFileName);

public sealed record RetentionResult(int Deleted, long BytesFreed, IReadOnlyList<string> Failed);

/// <summary>Database diagnostics, verified backups and staged (never automatic) restore.</summary>
public interface IDatabaseHealth
{
    /// <summary>Runs the checks on a separate connection (never the UI thread) and records the result in <c>IntegrityChecks</c>.</summary>
    Task<DatabaseCheckReport> CheckAsync(DatabaseCheckLevel level, Guid? jobId = null, CancellationToken cancellationToken = default);

    /// <summary>The most recent recorded report of this level, or null when never checked.</summary>
    Task<DatabaseCheckReport?> GetLastReportAsync(DatabaseCheckLevel level, CancellationToken cancellationToken = default);

    /// <summary>Writes an online backup into the backups folder (never overwriting) and validates it.</summary>
    Task<BackupValidation> CreateVerifiedBackupAsync(string reason, CancellationToken cancellationToken = default) =>
        CreateVerifiedBackupAsync(reason, null, cancellationToken);

    /// <summary>
    /// Phase 10: written under a temporary name, validated, then renamed and described by a manifest — a cancelled, failed or
    /// interrupted backup never appears as a backup. Cancellation removes the partial file.
    /// </summary>
    Task<BackupValidation> CreateVerifiedBackupAsync(string reason, IProgress<BackupProgress>? progress, CancellationToken cancellationToken);

    /// <summary>The backups folder: regular <c>.db</c> files only (links and partial files are never listed), newest first.</summary>
    IReadOnlyList<BackupInfo> ListBackups();

    /// <summary>Opens the backup read-only: integrity check, ArchiveX migration history, schema version, row counts.</summary>
    Task<BackupValidation> ValidateBackupAsync(string backupPath, CancellationToken cancellationToken = default);

    /// <summary>Phase 10: validation plus a comparison with the current catalog, for the confirmation dialog.</summary>
    Task<RestorePreview> PreviewRestoreAsync(string backupPath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Schedules a restore after the user confirmed it. Refused unless <paramref name="validation"/> says the backup is
    /// restorable and the file still has the validated SHA-256. The live database is not touched now; when it is readable a
    /// verified safety backup of it is written first.
    /// </summary>
    Task<ScheduledRestore> ScheduleRestoreAsync(BackupValidation validation, CancellationToken cancellationToken = default);

    ScheduledRestore? GetScheduledRestore();

    bool CancelScheduledRestore();

    /// <summary>The outcome of a restore applied at this start, if any.</summary>
    RestoreOutcome? GetLastRestoreOutcome();

    /// <summary>Phase 10: compares the catalog with the vault and referenced folders (presence only; nothing is changed).</summary>
    Task<CatalogStorageReport> CheckCatalogAgainstStorageAsync(CancellationToken cancellationToken = default);

    /// <summary>Phase 10: attaches a storage report to the last restore outcome (shown on the Recovery page).</summary>
    Task<CatalogStorageReport?> VerifyRestoredCatalogAsync(CancellationToken cancellationToken = default);

    BackupRetentionPolicy GetRetentionPolicy();

    Task SetRetentionPolicyAsync(BackupRetentionPolicy policy, CancellationToken cancellationToken = default);

    /// <summary>What retention would remove now (nothing when it is disabled). Nothing is deleted.</summary>
    Task<RetentionPlan> PlanRetentionAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes exactly the confirmed files of a plan, after re-checking each one and the protected backup.</summary>
    Task<RetentionResult> ApplyRetentionAsync(RetentionPlan confirmed, CancellationToken cancellationToken = default);

    /// <summary>Phase 10: a recorded suspicion that the database file is damaged (see <see cref="DatabaseDamageRecord"/>).</summary>
    DatabaseDamageRecord? GetDamageRecord();

    /// <summary>
    /// Phase 10, user decision: keep using a database that was refused as damaged. A copy of the damaged files is kept in
    /// <c>library\preserved\damaged-&lt;UTC&gt;\</c> first; the next start opens the database again.
    /// </summary>
    Task<string> AcceptDamagedDatabaseAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Phase 10: <c>library\database-health.json</c>. Written (outside the database, which is not written to) when a check or the
/// start-up probe finds physical damage. While it exists and is not accepted, the next start re-checks the database before
/// opening it and keeps it closed when the damage is confirmed.
/// </summary>
public sealed record DatabaseDamageRecord(DateTimeOffset DetectedUtc, string Source, DatabaseCheckLevel Level, IReadOnlyList<string> Findings)
{
    /// <summary>The user chose to keep using the database (a copy of the damaged files was preserved first).</summary>
    public DateTimeOffset? AcceptedUtc { get; init; }

    public string? PreservedCopy { get; init; }
}
