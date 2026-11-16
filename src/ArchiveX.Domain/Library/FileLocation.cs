using ArchiveX.Domain.Integrity;

namespace ArchiveX.Domain.Library;

/// <summary>
/// One physical place where an item's bytes can be found.
/// Managed locations point at a content-addressed blob; referenced locations point at a path.
/// A location never changes kind.
/// </summary>
public sealed record FileLocation
{
    public required Guid Id { get; init; }

    public required Guid ItemId { get; init; }

    public required StorageKind Kind { get; init; }

    /// <summary>Referenced only: the registered source folder, if any.</summary>
    public Guid? SourceId { get; init; }

    /// <summary>Referenced only: full path as found on disk (original casing preserved).</summary>
    public string? Path { get; init; }

    /// <summary>Managed only: the blob holding the bytes.</summary>
    public ContentHash BlobHash { get; init; }

    public required AvailabilityStatus Availability { get; init; }

    public long SizeBytes { get; init; }

    public DateTimeOffset? LastWriteUtc { get; init; }

    public DateTimeOffset? LastSeenUtc { get; init; }

    /// <summary>Throws if the record violates the managed/referenced invariants.</summary>
    public void Validate()
    {
        switch (Kind)
        {
            case StorageKind.Managed:
                if (BlobHash.IsEmpty || Path is not null || SourceId is not null)
                {
                    throw new InvalidOperationException("A managed location needs a blob hash and no path or source.");
                }

                break;
            case StorageKind.Referenced:
                if (string.IsNullOrWhiteSpace(Path) || !BlobHash.IsEmpty)
                {
                    throw new InvalidOperationException("A referenced location needs a path and no blob hash.");
                }

                break;
            default:
                throw new InvalidOperationException($"Unknown storage kind {Kind}.");
        }

        if (SizeBytes < 0)
        {
            throw new InvalidOperationException("Size cannot be negative.");
        }
    }
}
