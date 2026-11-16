using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Organization;

namespace ArchiveX.Application.Organization;

/// <summary>
/// Virtual collections. Adding an item never copies a file; deleting a collection never deletes items.
/// A smart collection has no manual members: its contents are the items matching its stored filter.
/// </summary>
public interface ICollectionService
{
    Task<LibraryCollection> CreateAsync(string name, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default);

    /// <summary>Creates a smart collection from the filter part of <paramref name="filter"/> (paging and trash state are ignored).</summary>
    /// <exception cref="ArgumentException">The filter is invalid or refers to a smart collection.</exception>
    Task<LibraryCollection> CreateSmartAsync(string name, ItemQuery filter, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default);

    /// <exception cref="Catalog.CatalogConflictException">The collection is not a smart collection.</exception>
    Task UpdateSmartFilterAsync(Guid collectionId, ItemQuery filter, CancellationToken cancellationToken = default);

    /// <summary>The stored filter of a smart collection, or null for a manual collection.</summary>
    Task<ItemQuery?> GetSmartFilterAsync(Guid collectionId, CancellationToken cancellationToken = default);

    Task<LibraryCollection?> GetAsync(Guid collectionId, CancellationToken cancellationToken = default);

    /// <summary>Direct children of <paramref name="parentId"/>, or root collections when null.</summary>
    Task<IReadOnlyList<LibraryCollection>> GetChildrenAsync(Guid? parentId, CancellationToken cancellationToken = default);

    /// <summary>Every collection (manual and smart), ordered by name; callers build the tree from ParentId.</summary>
    Task<IReadOnlyList<LibraryCollection>> ListAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Number of non-trashed direct members per manual collection (collections without members are omitted).</summary>
    Task<IReadOnlyDictionary<Guid, long>> CountMembersAsync(CancellationToken cancellationToken = default);

    Task RenameAsync(Guid collectionId, string name, CancellationToken cancellationToken = default);

    /// <exception cref="Catalog.CollectionCycleException">The move would create a cycle.</exception>
    Task MoveAsync(Guid collectionId, Guid? newParentId, CancellationToken cancellationToken = default);

    /// <summary>Deletes the collection and its memberships. Items are untouched.</summary>
    /// <exception cref="Catalog.CatalogConflictException">The collection still has child collections.</exception>
    Task DeleteAsync(Guid collectionId, CancellationToken cancellationToken = default);

    /// <summary>Adds items; items already in the collection are ignored. Returns the number added.</summary>
    /// <exception cref="Catalog.CatalogConflictException">The collection is a smart collection.</exception>
    Task<int> AddItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<int> RemoveItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LibraryCollection>> GetCollectionsForItemAsync(Guid itemId, CancellationToken cancellationToken = default);
}
