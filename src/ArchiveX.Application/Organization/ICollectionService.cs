using ArchiveX.Domain.Organization;

namespace ArchiveX.Application.Organization;

/// <summary>
/// Virtual collections. Adding an item never copies a file; deleting a collection never deletes items.
/// </summary>
public interface ICollectionService
{
    Task<LibraryCollection> CreateAsync(string name, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default);

    Task<LibraryCollection?> GetAsync(Guid collectionId, CancellationToken cancellationToken = default);

    /// <summary>Direct children of <paramref name="parentId"/>, or root collections when null.</summary>
    Task<IReadOnlyList<LibraryCollection>> GetChildrenAsync(Guid? parentId, CancellationToken cancellationToken = default);

    Task RenameAsync(Guid collectionId, string name, CancellationToken cancellationToken = default);

    /// <exception cref="Catalog.CollectionCycleException">The move would create a cycle.</exception>
    Task MoveAsync(Guid collectionId, Guid? newParentId, CancellationToken cancellationToken = default);

    /// <summary>Deletes the collection and its memberships. Items are untouched.</summary>
    /// <exception cref="Catalog.CatalogConflictException">The collection still has child collections.</exception>
    Task DeleteAsync(Guid collectionId, CancellationToken cancellationToken = default);

    /// <summary>Adds items; items already in the collection are ignored. Returns the number added.</summary>
    Task<int> AddItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<int> RemoveItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LibraryCollection>> GetCollectionsForItemAsync(Guid itemId, CancellationToken cancellationToken = default);
}
