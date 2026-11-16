using ArchiveX.Domain.Organization;

namespace ArchiveX.Application.Organization;

public interface ITagService
{
    /// <exception cref="Catalog.CatalogConflictException">A tag with the same name exists.</exception>
    Task<Tag> CreateAsync(string name, string? color = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Tag>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Number of non-trashed items per tag (tags without items are omitted).</summary>
    Task<IReadOnlyDictionary<Guid, long>> CountItemsAsync(CancellationToken cancellationToken = default);

    Task RenameAsync(Guid tagId, string name, CancellationToken cancellationToken = default);

    Task SetColorAsync(Guid tagId, string? color, CancellationToken cancellationToken = default);

    /// <summary>Deletes the tag and its assignments. Items are untouched.</summary>
    Task DeleteAsync(Guid tagId, CancellationToken cancellationToken = default);

    Task<int> AssignAsync(Guid tagId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<int> UnassignAsync(Guid tagId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Tag>> GetTagsForItemAsync(Guid itemId, CancellationToken cancellationToken = default);
}
