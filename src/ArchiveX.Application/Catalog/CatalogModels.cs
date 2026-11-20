using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;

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

    /// <summary>Phase 15: the file ID read by the scan (local NTFS only, ADR-110) and the serial of its volume.</summary>
    public string? FileId { get; init; }

    public long? VolumeSerial { get; init; }
}

/// <summary>A copy in the managed store. The blob must be registered first.</summary>
public sealed record NewManagedLocation(ContentHash BlobHash) : NewLocation;

public enum ItemSortField
{
    Name = 0,
    Added = 1,
    Size = 2,

    /// <summary>Best text match first. Only meaningful with <see cref="ItemQuery.Text"/>; otherwise sorts by name.</summary>
    Relevance = 3,
}

/// <summary>
/// Filter and keyset-pagination options for listing items. Every filter is optional and filters combine
/// with AND. The filter part (everything except paging and <see cref="Trashed"/>) is what a smart
/// collection stores.
/// </summary>
public sealed record ItemQuery
{
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 500;
    public const int MaxAddedWithinDays = 36_500;

    /// <summary>
    /// Free text. Matches the full-text index (name, extension, path, description, tags, collections; every
    /// term prefix-matched) or a name containing the text. Never interpreted as query syntax.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>Only items that have at least this kind of copy (None = no filter).</summary>
    public StoragePresence Storage { get; init; } = StoragePresence.None;

    public bool FavoritesOnly { get; init; }

    /// <summary>False lists active items; true lists the trash.</summary>
    public bool Trashed { get; init; }

    /// <summary>Only members of this (manual) collection.</summary>
    public Guid? CollectionId { get; init; }

    /// <summary>With <see cref="CollectionId"/>: also members of its descendant collections.</summary>
    public bool IncludeSubcollections { get; init; }

    public Guid? TagId { get; init; }

    /// <summary>Only items with a referenced copy inside this registered folder.</summary>
    public Guid? SourceId { get; init; }

    /// <summary>Coarse file type derived from the extension.</summary>
    public FileKind? Kind { get; init; }

    /// <summary>Inclusive lower size bound in bytes.</summary>
    public long? MinSizeBytes { get; init; }

    /// <summary>Exclusive upper size bound in bytes.</summary>
    public long? MaxSizeBytes { get; init; }

    /// <summary>Added at or after this instant.</summary>
    public DateTimeOffset? AddedFromUtc { get; init; }

    /// <summary>Added before this instant (exclusive).</summary>
    public DateTimeOffset? AddedBeforeUtc { get; init; }

    /// <summary>Added within the last N days, evaluated when the query runs (stays relative in smart collections).</summary>
    public int? AddedWithinDays { get; init; }

    /// <summary>
    /// Phase 12: compound conditions (AND / OR / NOT, grouping) combined with AND with every filter above. Its references to
    /// tags, collections and folders must be resolved to ids (<see cref="SearchReferenceResolver"/>); a reference to a deleted
    /// row matches nothing. Validated with <see cref="SearchExpression.Validate"/>.
    /// </summary>
    public SearchExpression? Where { get; init; }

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
