using ArchiveX.Domain.Integrity;

namespace ArchiveX.Application.Integrity;

/// <summary>A managed blob as the catalog records it, with its latest verification result.</summary>
public sealed record BlobRecord(
    ContentHash Hash,
    long SizeBytes,
    string RelativePath,
    DateTimeOffset StoredUtc,
    DateTimeOffset? LastVerifiedUtc,
    BlobVerificationStatus Status,
    DateTimeOffset? LastCheckedUtc,
    string? Detail);

/// <summary>Outcome of checking one blob.</summary>
public sealed record BlobCheckResult(ContentHash Hash, BlobVerificationStatus Status, string? Detail, DateTimeOffset CheckedUtc);

public sealed record BlobHealthCounts(
    int Total,
    int Verified,
    int NotVerified,
    int Missing,
    int Inaccessible,
    int Corrupted,
    int PathMismatch,
    long TotalBytes)
{
    public int Problems => Missing + Inaccessible + Corrupted + PathMismatch;
}

/// <summary>An item affected by a blob problem, with the other places its bytes may still exist.</summary>
public sealed record AffectedItem(Guid ItemId, string DisplayName, IReadOnlyList<string> ReferencedCopies);

public sealed record BlobProblem(BlobRecord Blob, IReadOnlyList<AffectedItem> Items);

/// <summary>Well-known <c>IntegrityChecks.target_kind</c> values.</summary>
public static class IntegrityTargets
{
    public const string Vault = "vault";
    public const string DatabaseQuick = "database.quick";
    public const string DatabaseFull = "database.full";
    public const string Backup = "database.backup";
}

/// <summary>One integrity run (vault verification, database check, backup validation).</summary>
public sealed record IntegrityRun(
    long Id,
    string TargetKind,
    string? TargetId,
    HealthStatus Result,
    DateTimeOffset? StartedUtc,
    DateTimeOffset CheckedUtc,
    Guid? JobId,
    string? DetailsJson);

public sealed record NewIntegrityRun(string TargetKind, HealthStatus Result, DateTimeOffset? StartedUtc, string? DetailsJson)
{
    public string? TargetId { get; init; }

    public Guid? JobId { get; init; }
}

/// <summary>Summary stored with a vault verification run (<c>IntegrityChecks.details</c>).</summary>
public sealed record VaultRunDetails
{
    public bool Completed { get; init; }

    public bool VaultReachable { get; init; } = true;

    public bool Incremental { get; init; }

    public int Total { get; init; }

    public int Checked { get; init; }

    public int SkippedRecentlyVerified { get; init; }

    public int Verified { get; init; }

    public int Missing { get; init; }

    public int Inaccessible { get; init; }

    public int Corrupted { get; init; }

    public int PathMismatch { get; init; }

    public long BytesRead { get; init; }

    public long DurationMs { get; init; }

    /// <summary>Files in <c>blobs/</c> that no catalog row describes (reported, never deleted).</summary>
    public int UnregisteredFiles { get; init; }

    /// <summary>A few unregistered file names, relative to the vault (no user paths).</summary>
    public IReadOnlyList<string> UnregisteredSamples { get; init; } = [];

    public int QuarantinedFiles { get; init; }

    public int StagingFiles { get; init; }

    public int Problems => Missing + Inaccessible + Corrupted + PathMismatch;
}

/// <summary>Persistence of integrity results (<c>ManagedBlobs.verify_*</c>, <c>IntegrityChecks</c>).</summary>
public interface IIntegrityStore
{
    /// <summary>Blobs ordered by hash, after <paramref name="afterHash"/> (keyset paging; bounded memory).</summary>
    Task<IReadOnlyList<BlobRecord>> GetBlobsAsync(string? afterHash, int limit, CancellationToken cancellationToken = default);

    Task<int> CountBlobsAsync(CancellationToken cancellationToken = default);

    /// <summary>Stores a batch of results in one short transaction. <c>last_verified_utc</c> only moves on success.</summary>
    Task SaveBlobResultsAsync(IReadOnlyList<BlobCheckResult> results, CancellationToken cancellationToken = default);

    Task<BlobHealthCounts> GetBlobCountsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BlobProblem>> GetBlobProblemsAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Which of <paramref name="hashes"/> are registered blobs.</summary>
    Task<IReadOnlySet<string>> FindRegisteredAsync(IReadOnlyCollection<string> hashes, CancellationToken cancellationToken = default);

    Task<long> RecordRunAsync(NewIntegrityRun run, CancellationToken cancellationToken = default);

    Task<IntegrityRun?> GetLatestRunAsync(string targetKind, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IntegrityRun>> GetRunsAsync(string? targetKind, int limit, CancellationToken cancellationToken = default);
}
