using System.Reflection;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Organization;

namespace ArchiveX.Application.Tests;

/// <summary>
/// Phase 20 completion (ADR-166): cross-collection operations copy or move memberships only. A move never leaves an item in neither
/// collection, a smart source can be copied but not moved, a smart target is refused, and trashed members stay where they are.
/// </summary>
public sealed class CollectionTransferTests
{
    private readonly MemoryCollections _store = new();
    private readonly CollectionTransferService _service;

    public CollectionTransferTests() => _service = new CollectionTransferService(_store, CatalogProxy.Create(_store));

    [Fact]
    public async Task Copying_a_collection_adds_every_active_member_and_leaves_the_source_unchanged()
    {
        var a = _store.Manual("A", 3);
        var b = _store.Manual("B");
        var shared = _store.Members[a][0];
        _store.Members[b].Add(shared);

        var result = await _service.TransferAllAsync(a, b, CollectionTransferMode.Copy, TestContext.Current.CancellationToken);

        Assert.Equal(new CollectionTransferResult(3, 2, 0), result);
        Assert.Equal(3, _store.Members[a].Count);
        Assert.Equal(_store.Members[a].ToHashSet(), _store.Members[b].ToHashSet());
    }

    [Fact]
    public async Task Moving_a_collection_empties_the_source_and_no_item_is_lost()
    {
        var a = _store.Manual("A", 1_234);
        var b = _store.Manual("B");
        var before = _store.Members[a].ToHashSet();

        var result = await _service.TransferAllAsync(a, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken);

        Assert.Equal(new CollectionTransferResult(1_234, 1_234, 1_234), result);
        Assert.Empty(_store.Members[a]);
        Assert.Equal(before, _store.Members[b].ToHashSet());
        Assert.True(_store.AddCalls > 1);                          // batched by the catalog's page size
        Assert.All(_store.BatchSizes, n => Assert.True(n <= CollectionTransferService.BatchSize));
    }

    [Fact]
    public async Task A_move_adds_to_the_target_before_it_removes_from_the_source()
    {
        var a = _store.Manual("A", 10);
        var b = _store.Manual("B");

        await _service.TransferAllAsync(a, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken);

        Assert.Equal(["add", "remove"], _store.Calls);
    }

    [Fact]
    public async Task A_move_interrupted_after_adding_leaves_items_in_both_and_running_it_again_finishes_it()
    {
        var a = _store.Manual("A", 5);
        var b = _store.Manual("B");
        var before = _store.Members[a].ToHashSet();
        _store.FailNextRemove = true;

        await Assert.ThrowsAsync<IOException>(() => _service.TransferAllAsync(a, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken));
        Assert.Equal(before, _store.Members[a].ToHashSet());       // still in the source …
        Assert.Equal(before, _store.Members[b].ToHashSet());       // … and already in the target: in both, never in neither

        var again = await _service.TransferAllAsync(a, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken);
        Assert.Equal(new CollectionTransferResult(5, 0, 5), again);
        Assert.Empty(_store.Members[a]);
        Assert.Equal(before, _store.Members[b].ToHashSet());
    }

    [Fact]
    public async Task Trashed_members_stay_where_they_are()
    {
        var a = _store.Manual("A", 4);
        var b = _store.Manual("B");
        var trashed = _store.Members[a][1];
        _store.Trashed.Add(trashed);

        var result = await _service.TransferAllAsync(a, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Considered);
        Assert.Equal([trashed], _store.Members[a]);
        Assert.DoesNotContain(trashed, _store.Members[b]);
    }

    [Fact]
    public async Task A_smart_source_is_copied_as_its_current_matches_and_cannot_be_moved()
    {
        var a = _store.Manual("A", 6);
        var smart = _store.Smart("Smart", new ItemQuery { CollectionId = a });
        var b = _store.Manual("B");

        var copied = await _service.TransferAllAsync(smart, b, CollectionTransferMode.Copy, TestContext.Current.CancellationToken);
        Assert.Equal(6, copied.Added);
        Assert.Equal(_store.Members[a].ToHashSet(), _store.Members[b].ToHashSet());

        await Assert.ThrowsAsync<CatalogConflictException>(() => _service.TransferAllAsync(smart, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken));
        Assert.Equal(6, _store.Members[a].Count);
    }

    [Fact]
    public async Task A_smart_target_the_same_collection_and_unknown_collections_are_refused_before_anything_changes()
    {
        var a = _store.Manual("A", 2);
        var smart = _store.Smart("Smart", new ItemQuery { FavoritesOnly = true });
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<CatalogConflictException>(() => _service.TransferAllAsync(a, smart, CollectionTransferMode.Copy, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => _service.TransferAllAsync(a, a, CollectionTransferMode.Move, ct));
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => _service.TransferAllAsync(a, Guid.NewGuid(), CollectionTransferMode.Copy, ct));
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => _service.TransferAllAsync(Guid.NewGuid(), a, CollectionTransferMode.Copy, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _service.TransferAllAsync(a, Guid.NewGuid(), (CollectionTransferMode)9, ct));
        Assert.Empty(_store.Calls);
    }

    [Fact]
    public async Task Chosen_items_are_transferred_once_and_items_outside_the_source_are_only_added()
    {
        var a = _store.Manual("A", 3);
        var b = _store.Manual("B");
        var outsider = Guid.NewGuid();
        var chosen = new[] { _store.Members[a][0], _store.Members[a][0], outsider, Guid.Empty };

        var result = await _service.TransferItemsAsync(a, b, chosen, CollectionTransferMode.Move, TestContext.Current.CancellationToken);

        Assert.Equal(new CollectionTransferResult(2, 2, 1), result);
        Assert.Equal(2, _store.Members[a].Count);
        Assert.Equal([chosen[0], outsider], _store.Members[b]);
    }

    [Fact]
    public async Task An_empty_source_changes_nothing()
    {
        var a = _store.Manual("A");
        var b = _store.Manual("B");

        Assert.Equal(CollectionTransferResult.Nothing, await _service.TransferAllAsync(a, b, CollectionTransferMode.Move, TestContext.Current.CancellationToken));
        Assert.Empty(_store.Calls);
    }

    /// <summary>In-memory collections with the membership semantics of <see cref="ICollectionService"/>.</summary>
    private sealed class MemoryCollections : ICollectionService
    {
        private readonly Dictionary<Guid, LibraryCollection> _collections = [];
        private readonly Dictionary<Guid, ItemQuery> _filters = [];

        public Dictionary<Guid, List<Guid>> Members { get; } = [];

        public HashSet<Guid> Trashed { get; } = [];

        public List<string> Calls { get; } = [];

        public List<int> BatchSizes { get; } = [];

        public int AddCalls => Calls.Count(c => c == "add");

        public bool FailNextRemove { get; set; }

        public Guid Manual(string name, int members = 0)
        {
            var c = New(name, smart: false);
            Members[c] = [.. Enumerable.Range(0, members).Select(_ => Guid.NewGuid())];
            return c;
        }

        public Guid Smart(string name, ItemQuery filter)
        {
            var c = New(name, smart: true);
            _filters[c] = filter;
            return c;
        }

        private Guid New(string name, bool smart)
        {
            var id = Guid.NewGuid();
            _collections[id] = new LibraryCollection { Id = id, Name = name, IsSmart = smart, CreatedUtc = DateTimeOffset.UnixEpoch, ModifiedUtc = DateTimeOffset.UnixEpoch };
            return id;
        }

        public IEnumerable<Guid> Match(ItemQuery query)
        {
            var source = query.CollectionId is { } id && _collections.TryGetValue(id, out var c) && c.IsSmart ? Match(_filters[id]) : Members[query.CollectionId!.Value];
            return source.Where(i => Trashed.Contains(i) == query.Trashed);
        }

        public Task<LibraryCollection?> GetAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_collections.GetValueOrDefault(collectionId));

        public Task<ItemQuery?> GetSmartFilterAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_filters.GetValueOrDefault(collectionId));

        public Task<int> AddItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
        {
            Calls.Add("add");
            BatchSizes.Add(itemIds.Count);
            if (_collections[collectionId].IsSmart)
            {
                throw new CatalogConflictException("smart");
            }

            var list = Members[collectionId];
            var added = 0;
            foreach (var id in itemIds.Where(id => !list.Contains(id)))
            {
                list.Add(id);
                added++;
            }

            return Task.FromResult(added);
        }

        public Task<int> RemoveItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
        {
            Calls.Add("remove");
            if (FailNextRemove)
            {
                FailNextRemove = false;
                throw new IOException("simulated stop between add and remove");
            }

            var set = itemIds.ToHashSet();
            return Task.FromResult(Members[collectionId].RemoveAll(set.Contains));
        }

        public Task<LibraryCollection> CreateAsync(string name, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LibraryCollection> CreateSmartAsync(string name, ItemQuery filter, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task UpdateSmartFilterAsync(Guid collectionId, ItemQuery filter, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<LibraryCollection>> GetChildrenAsync(Guid? parentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<LibraryCollection>> ListAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, long>> CountMembersAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RenameAsync(Guid collectionId, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MoveAsync(Guid collectionId, Guid? newParentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteAsync(Guid collectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<LibraryCollection>> GetCollectionsForItemAsync(Guid itemId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A catalog that answers only <see cref="ILibraryCatalog.QueryItemsAsync"/>, with keyset-like paging over the store.</summary>
    public class CatalogProxy : DispatchProxy
    {
        private MemoryCollections? _store;

        internal static ILibraryCatalog Create(object store)
        {
            var proxy = Create<ILibraryCatalog, CatalogProxy>();
            ((CatalogProxy)(object)proxy)._store = (MemoryCollections)store;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ILibraryCatalog.QueryItemsAsync))
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            var query = (ItemQuery)args![0]!;
            var all = _store!.Match(query).ToList();
            var start = query.Cursor is null ? 0 : int.Parse(query.Cursor, System.Globalization.CultureInfo.InvariantCulture);
            var items = all.Skip(start).Take(query.PageSize).Select(id => new LibraryItem
            {
                Id = id,
                DisplayName = "item",
                Extension = ".jpg",
                Storage = StoragePresence.Referenced,
                Availability = AvailabilityStatus.Unknown,
                AddedUtc = DateTimeOffset.UnixEpoch,
                ModifiedUtc = DateTimeOffset.UnixEpoch,
            }).ToList();
            var next = start + items.Count < all.Count ? (start + items.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return Task.FromResult(new Page<LibraryItem>(items, next));
        }
    }
}
