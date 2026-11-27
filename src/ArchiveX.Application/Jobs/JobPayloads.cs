using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Jobs;

namespace ArchiveX.Application.Jobs;

/// <summary>Input of a vault verification job.</summary>
public sealed record BlobVerificationPayload
{
    /// <summary>Skip blobs verified successfully within <see cref="RecentDays"/> (routine maintenance).</summary>
    public bool Incremental { get; init; }

    public int RecentDays { get; init; } = 30;

    /// <summary>Read throttle in MiB/s for background maintenance; null reads at full speed.</summary>
    public int? ThrottleMiBPerSecond { get; init; }
}

public sealed record FolderScanPayload(Guid SourceId);

/// <summary>Phase 15: input of a source removal job (a folder removed while it still had catalogued files, ADR-111).</summary>
public sealed record SourceRemovalPayload(Guid SourceId);

public sealed record ImportBatchFile(string Path)
{
    public Guid? AttachToItemId { get; init; }
}

public sealed record ImportBatchPayload(IReadOnlyList<ImportBatchFile> Files);

public sealed record DatabaseCheckPayload(DatabaseCheckLevel Level);

/// <summary>Phase 10: input of a blob restore job: the folder holding the user's own copy (searched recursively, read-only).</summary>
public sealed record BlobRestorePayload(string Folder);

/// <summary>Phase 10: outcome of a blob restore job.</summary>
public sealed record BlobRestoreResult(int Needed, int Restored, int NotFound, int Mismatched, int Failed, long FilesExamined)
{
    /// <summary>Up to 50 hashes that could not be restored (no matching copy was found): unrecoverable from this folder.</summary>
    public IReadOnlyList<string> NotRestoredSample { get; init; } = [];
}

/// <summary>What a search-index job (<see cref="JobKind.SearchIndexRebuild"/>) does. Values are persisted in payloads.</summary>
public enum SearchIndexScope
{
    /// <summary>Rebuild both full-text tables from the catalog (user-started repair).</summary>
    Full = 0,

    /// <summary>Fill only the missing name trigram rows (after the schema 6 upgrade; maintenance).</summary>
    NameTrigrams = 1,
}

/// <summary>Phase 12: input of a search-index job. A job without payload is a full rebuild (Phase 6 jobs).</summary>
public sealed record SearchIndexPayload(SearchIndexScope Scope);

/// <summary>Deduplication keys: at most one active job per key.</summary>
public static class JobDedupKeys
{
    public const string Vault = "integrity:vault";
    public const string Duplicates = "duplicates";
    public const string SearchIndex = "database:search-index";
    public const string Cache = "cache:maintenance";
    public const string BlobRestore = "recovery:blob-restore";

    public static string Scan(Guid sourceId) => "scan:" + sourceId.ToString("D");

    public static string RemoveSource(Guid sourceId) => "source-removal:" + sourceId.ToString("D");

    public static string DatabaseCheck(DatabaseCheckLevel level) => "database:" + level.ToString().ToLowerInvariant();
}

/// <summary>Ready-made requests used by the UI and the maintenance planner.</summary>
public static class JobRequests
{
    public static JobRequest VerifyVault(JobPriority priority, bool incremental, int? throttleMiBPerSecond = null) =>
        new(JobKind.BlobVerification, priority)
        {
            PayloadJson = JobJson.Serialize(new BlobVerificationPayload { Incremental = incremental, ThrottleMiBPerSecond = throttleMiBPerSecond }),
            DedupKey = JobDedupKeys.Vault,
        };

    public static JobRequest CheckDatabase(JobPriority priority, DatabaseCheckLevel level) =>
        new(JobKind.DatabaseCheck, priority)
        {
            PayloadJson = JobJson.Serialize(new DatabaseCheckPayload(level)),
            DedupKey = JobDedupKeys.DatabaseCheck(level),
            Subject = level.ToString(),
        };

    public static JobRequest Scan(Guid sourceId, string sourceName, JobPriority priority = JobPriority.User) =>
        new(JobKind.FolderScan, priority)
        {
            PayloadJson = JobJson.Serialize(new FolderScanPayload(sourceId)),
            DedupKey = JobDedupKeys.Scan(sourceId),
            Subject = sourceName,
        };

    /// <summary>Imports are never deduplicated: importing the same files twice on purpose is the user's choice.</summary>
    public static JobRequest Import(IReadOnlyList<ImportBatchFile> files, string subject) =>
        new(JobKind.ManagedImport, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new ImportBatchPayload(files)),
            Subject = subject,
        };

    /// <param name="priority">User for the Analyze button; Maintenance for the opt-in background hashing (Phase 19).</param>
    public static JobRequest AnalyzeDuplicates(JobPriority priority = JobPriority.User) =>
        new(JobKind.DuplicateAnalysis, priority) { DedupKey = JobDedupKeys.Duplicates };

    public static JobRequest RebuildSearchIndex(JobPriority priority = JobPriority.User) =>
        new(JobKind.SearchIndexRebuild, priority)
        {
            PayloadJson = JobJson.Serialize(new SearchIndexPayload(SearchIndexScope.Full)),
            DedupKey = JobDedupKeys.SearchIndex,
        };

    /// <summary>Phase 12: fill the name trigram table of a library upgraded to schema 6 (ADR-087).</summary>
    public static JobRequest BuildNameIndex() =>
        new(JobKind.SearchIndexRebuild, JobPriority.Maintenance)
        {
            PayloadJson = JobJson.Serialize(new SearchIndexPayload(SearchIndexScope.NameTrigrams)),
            DedupKey = JobDedupKeys.SearchIndex,
            Subject = "names",
        };

    /// <summary>Phase 10: restore missing/damaged vault blobs from <paramref name="folder"/> (the user's copy).</summary>
    public static JobRequest RestoreBlobs(string folder) =>
        new(JobKind.BlobRestore, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new BlobRestorePayload(folder)),
            DedupKey = JobDedupKeys.BlobRestore,
            Subject = System.IO.Path.GetFileName(folder.TrimEnd('\\', '/')),
        };

    /// <summary>Phase 15: move the items of a removed folder to Trash in batches (files untouched).</summary>
    public static JobRequest RemoveSource(Guid sourceId, string sourceName) =>
        new(JobKind.SourceRemoval, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new SourceRemovalPayload(sourceId)),
            DedupKey = JobDedupKeys.RemoveSource(sourceId),
            Subject = sourceName,
        };

    public static JobRequest CacheMaintenance(JobPriority priority = JobPriority.Maintenance) =>
        new(JobKind.CacheMaintenance, priority) { DedupKey = JobDedupKeys.Cache };
}
