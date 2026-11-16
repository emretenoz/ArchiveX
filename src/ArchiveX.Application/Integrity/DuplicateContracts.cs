using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Integrity;

/// <summary>A referenced file whose size matches another physical copy and that has no current content hash.</summary>
public sealed record HashCandidate(Guid LocationId, Guid ItemId, string Path, long SizeBytes, DateTimeOffset? LastWriteUtc);

/// <summary>A hash computed for a referenced location, valid only for the size and write time it was read at.</summary>
public sealed record LocationHash(Guid LocationId, ContentHash Hash, long SizeBytes, DateTimeOffset? LastWriteUtc, DateTimeOffset HashedUtc);

/// <summary>One physical copy in a duplicate group. A managed copy is one blob, however many items share it.</summary>
public sealed record DuplicateCopy(
    StorageKind Kind,
    Guid? LocationId,
    string? Path,
    AvailabilityStatus Availability,
    IReadOnlyList<DuplicateItemRef> Items);

public sealed record DuplicateItemRef(Guid ItemId, string DisplayName);

/// <summary>Files with byte-identical content (same SHA-256), confirmed cryptographically, never by name/size/time.</summary>
public sealed record DuplicateGroup(
    ContentHash Hash,
    long SizeBytes,
    int PhysicalCopies,
    int ManagedCopies,
    int ReferencedCopies,
    IReadOnlyList<DuplicateCopy> Copies)
{
    /// <summary>Space used by every copy beyond the first. An estimate: removing files is always the user's decision.</summary>
    public long ExtraBytes => (long)Math.Max(0, PhysicalCopies - 1) * SizeBytes;
}

public sealed record DuplicateSummary(
    int Groups,
    long ExtraCopies,
    long ExtraBytes,
    long CandidatesNeedingHash,
    int BlobsSharedByItems,
    DateTimeOffset? LastAnalysisUtc);

/// <summary>Keyset cursor for groups ordered by extra bytes (descending) then hash.</summary>
public sealed record DuplicateCursor(long ExtraBytes, string Hash);

public interface IDuplicateCatalog
{
    /// <summary>
    /// Referenced, available locations whose size equals that of at least one other physical copy (another referenced file
    /// or a managed blob) and whose stored hash is missing or stale. Ordered by size, then location id (keyset).
    /// </summary>
    Task<IReadOnlyList<HashCandidate>> GetHashCandidatesAsync(CandidateCursor? after, int limit, CancellationToken cancellationToken = default);

    Task<(long Count, long Bytes)> CountHashCandidatesAsync(CancellationToken cancellationToken = default);

    /// <summary>Stores hashes only where the location still has the size and write time that were read.</summary>
    Task<int> SaveHashesAsync(IReadOnlyList<LocationHash> hashes, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DuplicateGroup>> GetGroupsAsync(DuplicateCursor? after, int limit, CancellationToken cancellationToken = default);

    Task<DuplicateSummary> GetSummaryAsync(CancellationToken cancellationToken = default);
}

/// <summary>Keyset cursor for hash candidates (ordered by size, then location id).</summary>
public sealed record CandidateCursor(long SizeBytes, Guid LocationId);
