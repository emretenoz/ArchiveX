using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Catalog;

/// <summary>
/// The library catalog: logical items and their physical locations. It records metadata only;
/// it never reads, moves, modifies or deletes files on disk.
/// </summary>
public interface ILibraryCatalog
{
    /// <summary>Adds an item with its first location in one transaction and indexes it for search.</summary>
    /// <exception cref="CatalogConflictException">The referenced path is already catalogued.</exception>
    /// <exception cref="CatalogNotFoundException">The managed blob is not registered.</exception>
    Task<LibraryItem> AddItemAsync(NewLibraryItem item, NewLocation location, CancellationToken cancellationToken = default);

    /// <summary>Adds another copy (for example a managed copy of a referenced file).</summary>
    Task<FileLocation> AddLocationAsync(Guid itemId, NewLocation location, CancellationToken cancellationToken = default);

    Task<LibraryItem?> GetItemAsync(Guid itemId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileLocation>> GetLocationsAsync(Guid itemId, CancellationToken cancellationToken = default);

    /// <summary>Finds the item that has a referenced location at <paramref name="path"/> (case-insensitive).</summary>
    Task<LibraryItem?> FindByPathAsync(string path, CancellationToken cancellationToken = default);

    Task<Page<LibraryItem>> QueryItemsAsync(ItemQuery query, CancellationToken cancellationToken = default);

    /// <summary>Counts items matching the filters of <paramref name="query"/> (paging is ignored).</summary>
    Task<long> CountItemsAsync(ItemQuery query, CancellationToken cancellationToken = default);

    Task RenameAsync(Guid itemId, string displayName, CancellationToken cancellationToken = default);

    Task SetDescriptionAsync(Guid itemId, string? description, CancellationToken cancellationToken = default);

    Task SetFavoriteAsync(IReadOnlyCollection<Guid> itemIds, bool isFavorite, CancellationToken cancellationToken = default);

    /// <summary>Moves items to the ArchiveX trash. Files on disk are not touched.</summary>
    Task MoveToTrashAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores items from ArchiveX Trash (catalog only; files are not touched). An item whose only copies are in a removed folder is not
    /// restored: the result names the folder to add again instead (CHECK2-001).
    /// </summary>
    Task<TrashRestoreResult> RestoreFromTrashAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    /// <summary>Items in ArchiveX Trash, most recently trashed first (CHECK2-001).</summary>
    Task<IReadOnlyList<TrashEntry>> ListTrashAsync(int offset, int limit, CancellationToken cancellationToken = default);

    Task SetLocationAvailabilityAsync(Guid locationId, AvailabilityStatus availability, DateTimeOffset? seenUtc, CancellationToken cancellationToken = default);

    /// <summary>Records a blob that exists in the managed store. Idempotent for identical records.</summary>
    Task RegisterBlobAsync(ManagedBlob blob, CancellationToken cancellationToken = default);

    Task<ManagedBlob?> GetBlobAsync(ContentHash hash, CancellationToken cancellationToken = default);

    /// <summary>Number of managed locations (and retained versions) that reference the blob.</summary>
    Task<int> GetBlobReferenceCountAsync(ContentHash hash, CancellationToken cancellationToken = default);
}
