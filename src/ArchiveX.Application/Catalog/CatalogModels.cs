using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Catalog;

/// <summary>Metadata for a new logical item.</summary>
public sealed record NewLibraryItem(string DisplayName, long SizeBytes)
{
    public string? Description { get; init; }

    public ContentHash ContentHash { get; init; }
}

/// <summary>Where the bytes of a new item (or an additional copy) live.</summary>
public abstract record NewLocation;

/// <summary>An existing file indexed in place. ArchiveX never modifies it.</summary>
public sealed record NewReferencedLocation(string Path, long SizeBytes) : NewLocation
{
    public Guid? SourceId { get; init; }

    public DateTimeOffset? LastWriteUtc { get; init; }

    public AvailabilityStatus Availability { get; init; } = AvailabilityStatus.Available;
}

/// <summary>A copy in the managed store. The blob must be registered first.</summary>
public sealed record NewManagedLocation(ContentHash BlobHash) : NewLocation;

public enum ItemSortField
{
    Name = 0,
    Added = 1,
    Size = 2,
}

/// <summary>Filter and keyset-pagination options for listing items.</summary>
public sealed record ItemQuery
{
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 500;

    /// <summary>Only items that have at least this kind of copy (None = no filter).</summary>
    public StoragePresence Storage { get; init; } = StoragePresence.None;

    public bool FavoritesOnly { get; init; }

    /// <summary>False lists active items; true lists the trash.</summary>
    public bool Trashed { get; init; }

    public Guid? CollectionId { get; init; }

    public Guid? TagId { get; init; }

    public ItemSortField Sort { get; init; } = ItemSortField.Name;

    public bool Descending { get; init; }

    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>Opaque cursor from the previous page's <see cref="Page{T}.NextCursor"/>.</summary>
    public string? Cursor { get; init; }
}

public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor)
{
    public bool HasMore => NextCursor is not null;
}

/// <summary>Real numbers from the catalog. Managed bytes count each stored blob once.</summary>
public sealed record CatalogStatistics(
    long ItemCount,
    long ManagedItemCount,
    long ReferencedItemCount,
    long TrashedItemCount,
    long ManagedStoredBytes,
    long ReferencedBytes,
    long CollectionCount,
    long TagCount,
    long SourceCount);
