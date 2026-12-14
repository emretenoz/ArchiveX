using ArchiveX.Application.Catalog;

namespace ArchiveX.Application.Organization;

// Phase 20 completion (ADR-166): cross-collection operations. Collections are virtual (ADR on Phase 4): adding or removing a member
// never copies, moves or deletes a file, so these operations change catalog memberships only and need no file-operation preview.

/// <summary>What a transfer does with the source collection's membership.</summary>
public enum CollectionTransferMode
{
    /// <summary>The items become members of the target as well; the source is unchanged.</summary>
    Copy = 1,

    /// <summary>The items become members of the target and stop being members of the source.</summary>
    Move = 2,
}

/// <summary>
/// The outcome of a transfer. <see cref="Considered"/> counts the items the transfer looked at, <see cref="Added"/> the new
/// memberships of the target (items already in it are not counted), <see cref="Removed"/> the memberships taken from the source.
/// </summary>
public sealed record CollectionTransferResult(int Considered, int Added, int Removed)
{
    public static CollectionTransferResult Nothing { get; } = new(0, 0, 0);
}

/// <summary>
/// Copies or moves memberships from one collection to another: a whole collection, or chosen items. The target must be a manual
/// collection other than the source. A smart source can be copied (its current matches become manual members of the target) but not
/// moved, because a smart collection has no members to take away. Only active items are transferred; members in the trash stay where
/// they are.
/// </summary>
/// <remarks>
/// A move adds to the target first and removes from the source afterwards, one batch at a time. If the process stops in between, an
/// item is in both collections — never in neither — and running the move again finishes it (adding is idempotent).
/// </remarks>
public sealed class CollectionTransferService
{
    /// <summary>Items handled per catalog call (the catalog's largest page).</summary>
    public const int BatchSize = ItemQuery.MaxPageSize;

    /// <summary>Upper bound for one transfer, so a mistaken smart filter cannot run away.</summary>
    public const int MaxItems = 100_000;

    private readonly ICollectionService _collections;
    private readonly ILibraryCatalog _catalog;

    public CollectionTransferService(ICollectionService collections, ILibraryCatalog catalog)
    {
        _collections = collections;
        _catalog = catalog;
    }

    /// <summary>Transfers every active member (or, for a smart source, every current match) of <paramref name="sourceId"/>.</summary>
    /// <exception cref="ArgumentException">Source and target are the same collection.</exception>
    /// <exception cref="CatalogConflictException">The target is a smart collection, or a smart source is moved, or the transfer is too large.</exception>
    /// <exception cref="CatalogNotFoundException">Source or target does not exist.</exception>
    public async Task<CollectionTransferResult> TransferAllAsync(
        Guid sourceId,
        Guid targetId,
        CollectionTransferMode mode,
        CancellationToken cancellationToken = default)
    {
        var (source, _) = await CheckAsync(sourceId, targetId, mode, cancellationToken).ConfigureAwait(false);
        var filter = source.IsSmart
            ? await _collections.GetSmartFilterAsync(sourceId, cancellationToken).ConfigureAwait(false)
                ?? throw new CatalogConflictException("The smart collection has no filter.")
            : new ItemQuery { CollectionId = sourceId };

        // The member list is read completely before anything changes: removing members while paging through them would move the
        // cursor under the reader.
        var ids = await ReadIdsAsync(filter, cancellationToken).ConfigureAwait(false);
        return await ApplyAsync(sourceId, targetId, mode, ids, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Transfers chosen items. For a move, items that are not members of the source are only added to the target.</summary>
    public async Task<CollectionTransferResult> TransferItemsAsync(
        Guid sourceId,
        Guid targetId,
        IReadOnlyCollection<Guid> itemIds,
        CollectionTransferMode mode,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        await CheckAsync(sourceId, targetId, mode, cancellationToken).ConfigureAwait(false);
        var ids = itemIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count > MaxItems)
        {
            throw new CatalogConflictException($"At most {MaxItems} items can be transferred at once.");
        }

        return await ApplyAsync(sourceId, targetId, mode, ids, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(Domain.Organization.LibraryCollection Source, Domain.Organization.LibraryCollection Target)> CheckAsync(
        Guid sourceId,
        Guid targetId,
        CollectionTransferMode mode,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (sourceId == targetId)
        {
            throw new ArgumentException("Source and target must be different collections.", nameof(targetId));
        }

        var source = await _collections.GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Collection {sourceId} was not found.");
        var target = await _collections.GetAsync(targetId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Collection {targetId} was not found.");
        if (target.IsSmart)
        {
            throw new CatalogConflictException("Items cannot be added to a smart collection.");
        }

        if (source.IsSmart && mode == CollectionTransferMode.Move)
        {
            throw new CatalogConflictException("A smart collection has no members to move; copy its matches instead.");
        }

        return (source, target);
    }

    private async Task<List<Guid>> ReadIdsAsync(ItemQuery filter, CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();
        var query = filter with { Trashed = false, PageSize = BatchSize, Cursor = null };
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await _catalog.QueryItemsAsync(query, cancellationToken).ConfigureAwait(false);
            ids.AddRange(page.Items.Select(i => i.Id));
            if (ids.Count > MaxItems)
            {
                throw new CatalogConflictException($"At most {MaxItems} items can be transferred at once.");
            }

            if (!page.HasMore)
            {
                return ids;
            }

            query = query with { Cursor = page.NextCursor };
        }
    }

    private async Task<CollectionTransferResult> ApplyAsync(
        Guid sourceId,
        Guid targetId,
        CollectionTransferMode mode,
        List<Guid> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return CollectionTransferResult.Nothing;
        }

        int added = 0, removed = 0;
        foreach (var batch in ids.Chunk(BatchSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            added += await _collections.AddItemsAsync(targetId, batch, cancellationToken).ConfigureAwait(false);
            if (mode == CollectionTransferMode.Move)
            {
                // Not cancellable between the two calls: once the target has the batch, the source gives it up.
                removed += await _collections.RemoveItemsAsync(sourceId, batch, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return new CollectionTransferResult(ids.Count, added, removed);
    }
}
