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

public sealed record ImportBatchFile(string Path)
{
    public Guid? AttachToItemId { get; init; }
}

public sealed record ImportBatchPayload(IReadOnlyList<ImportBatchFile> Files);

public sealed record DatabaseCheckPayload(DatabaseCheckLevel Level);

/// <summary>Deduplication keys: at most one active job per key.</summary>
public static class JobDedupKeys
{
    public const string Vault = "integrity:vault";
    public const string Duplicates = "duplicates";
    public const string SearchIndex = "database:search-index";
    public const string Cache = "cache:maintenance";

    public static string Scan(Guid sourceId) => "scan:" + sourceId.ToString("D");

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

    public static JobRequest AnalyzeDuplicates() =>
        new(JobKind.DuplicateAnalysis, JobPriority.User) { DedupKey = JobDedupKeys.Duplicates };

    public static JobRequest RebuildSearchIndex() =>
        new(JobKind.SearchIndexRebuild, JobPriority.User) { DedupKey = JobDedupKeys.SearchIndex };

    public static JobRequest CacheMaintenance(JobPriority priority = JobPriority.Maintenance) =>
        new(JobKind.CacheMaintenance, priority) { DedupKey = JobDedupKeys.Cache };
}
