using System.Reflection;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Organization;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>
/// Phase 20 completion (ADR-166): the Collections page offers "Copy items to…" and "Move items to…". Targets are the other manual
/// collections; the result message says what happened in words; a refused transfer says why and changes nothing.
/// </summary>
public sealed class CollectionTransferViewModelTests
{
    private readonly MemoryCollections _store = new();
    private readonly ResourceFileLocalizer _l = new();
    private readonly CollectionsViewModel _vm;

    public CollectionTransferViewModelTests()
    {
        var catalog = MemoryCatalog.Create(_store);
        _vm = new CollectionsViewModel(_store, catalog, new CollectionTransferService(_store, catalog), _l, NullLogger<CollectionsViewModel>.Instance);
    }

    private CollectionNode Node(Guid id) => Flatten(_vm.Roots).Single(n => n.Id == id);

    private static IEnumerable<CollectionNode> Flatten(IEnumerable<CollectionNode> nodes) => nodes.SelectMany(n => Flatten(n.Children).Prepend(n));

    [Fact]
    public async Task Targets_are_the_other_manual_collections()
    {
        var a = _store.Add("Gezi", members: 2);
        var b = _store.Add("Aile");
        var child = _store.Add("Kapadokya", parent: b);
        _store.Add("Son eklenenler", smart: true);
        await _vm.LoadAsync();

        _vm.Selected = Node(a);
        var targets = _vm.TransferTargets();

        Assert.Equal([b, child], targets.Select(t => t.Id!.Value).ToHashSet());
        Assert.DoesNotContain(targets, t => t.Id == a);
    }

    [Fact]
    public async Task Moving_items_reports_the_count_in_words_and_updates_the_counts()
    {
        var a = _store.Add("Gezi", members: 3);
        var b = _store.Add("Aile");
        await _vm.LoadAsync();
        _vm.Selected = Node(a);

        await _vm.TransferSelectedAsync(b, CollectionTransferMode.Move);

        Assert.Equal(NoticeSeverity.Success, _vm.MessageSeverity);
        Assert.Equal(_l.Text("Collections_TransferMoved", "3", "Aile", "3", "Gezi"), _vm.Message);
        Assert.Empty(_store.Members[a]);
        Assert.Equal(3, _store.Members[b].Count);
        Assert.Equal(_l.Text("Library_Count", "3"), Node(b).CountText);
    }

    [Fact]
    public async Task Copying_says_how_many_were_new_in_the_target()
    {
        var a = _store.Add("Gezi", members: 3);
        var b = _store.Add("Aile");
        _store.Members[b].Add(_store.Members[a][0]);
        await _vm.LoadAsync();
        _vm.Selected = Node(a);

        await _vm.TransferSelectedAsync(b, CollectionTransferMode.Copy);

        Assert.Equal(_l.Text("Collections_TransferCopied", "3", "Aile", "2", "Gezi"), _vm.Message);
        Assert.Equal(3, _store.Members[a].Count);
    }

    [Fact]
    public async Task Moving_from_a_smart_collection_is_refused_with_its_own_reason()
    {
        var smart = _store.Add("Son eklenenler", smart: true);
        var b = _store.Add("Aile");
        await _vm.LoadAsync();
        _vm.Selected = Node(smart);

        await _vm.TransferSelectedAsync(b, CollectionTransferMode.Move);

        Assert.Equal(NoticeSeverity.Error, _vm.MessageSeverity);
        Assert.Equal(_l.Text("Collections_TransferSmartMove"), _vm.Message);
        Assert.Empty(_store.Members[b]);
    }

    [Fact]
    public async Task An_empty_collection_says_there_is_nothing_to_transfer()
    {
        var a = _store.Add("Boş");
        var b = _store.Add("Aile");
        await _vm.LoadAsync();
        _vm.Selected = Node(a);

        await _vm.TransferSelectedAsync(b, CollectionTransferMode.Copy);

        Assert.Equal(_l.Text("Collections_TransferNothing", "0", "Aile", "0", "Boş"), _vm.Message);
    }

    [Fact]
    public async Task Every_new_text_exists_in_Turkish_too()
    {
        var tr = new ResourceFileLocalizer("tr-TR");
        foreach (var key in new[]
        {
            "Collections_TransferCopyTitle", "Collections_TransferMoveTitle", "Collections_TransferHeader", "Collections_TransferExplain",
            "Collections_TransferSmartExplain", "Collections_TransferCopyButton", "Collections_TransferMoveButton", "Collections_TransferNoTargets",
            "Collections_TransferCopied", "Collections_TransferMoved", "Collections_TransferNothing", "Collections_TransferRefused",
            "Collections_TransferSmartMove", "Collections_CopyMembersText/Text", "Collections_MoveMembersText/Text",
        })
        {
            Assert.False(string.IsNullOrWhiteSpace(tr.GetString(key)));
        }

        await Task.CompletedTask;
    }

    /// <summary>In-memory collections with the membership semantics of <see cref="ICollectionService"/>.</summary>
    private sealed class MemoryCollections : ICollectionService
    {
        private readonly List<LibraryCollection> _all = [];

        public Dictionary<Guid, List<Guid>> Members { get; } = [];

        public Guid Add(string name, int members = 0, Guid? parent = null, bool smart = false)
        {
            var c = new LibraryCollection { Id = Guid.NewGuid(), ParentId = parent, Name = name, IsSmart = smart, CreatedUtc = DateTimeOffset.UnixEpoch, ModifiedUtc = DateTimeOffset.UnixEpoch };
            _all.Add(c);
            Members[c.Id] = [.. Enumerable.Range(0, members).Select(_ => Guid.NewGuid())];
            return c.Id;
        }

        public Task<IReadOnlyList<LibraryCollection>> ListAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LibraryCollection>>([.. _all.OrderBy(c => c.Name, StringComparer.Ordinal)]);

        public Task<IReadOnlyDictionary<Guid, long>> CountMembersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, long>>(Members.Where(m => m.Value.Count > 0).ToDictionary(m => m.Key, m => (long)m.Value.Count));

        public Task<LibraryCollection?> GetAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_all.FirstOrDefault(c => c.Id == collectionId));

        public Task<ItemQuery?> GetSmartFilterAsync(Guid collectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_all.Any(c => c.Id == collectionId && c.IsSmart) ? new ItemQuery { FavoritesOnly = true } : null);

        public Task<int> AddItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
        {
            var list = Members[collectionId];
            var added = itemIds.Where(i => !list.Contains(i)).ToList();
            list.AddRange(added);
            return Task.FromResult(added.Count);
        }

        public Task<int> RemoveItemsAsync(Guid collectionId, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(Members[collectionId].RemoveAll(itemIds.Contains));

        public Task<LibraryCollection> CreateAsync(string name, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LibraryCollection> CreateSmartAsync(string name, ItemQuery filter, Guid? parentId = null, string? description = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task UpdateSmartFilterAsync(Guid collectionId, ItemQuery filter, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<LibraryCollection>> GetChildrenAsync(Guid? parentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task RenameAsync(Guid collectionId, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MoveAsync(Guid collectionId, Guid? newParentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteAsync(Guid collectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<LibraryCollection>> GetCollectionsForItemAsync(Guid itemId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A catalog over <see cref="MemoryCollections"/>: members of a manual collection; a smart filter matches nothing.</summary>
    public class MemoryCatalog : DispatchProxy
    {
        private MemoryCollections? _store;

        internal static ILibraryCatalog Create(object store)
        {
            var proxy = Create<ILibraryCatalog, MemoryCatalog>();
            ((MemoryCatalog)(object)proxy)._store = (MemoryCollections)store;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var query = (ItemQuery)args![0]!;
            var ids = query.CollectionId is { } id ? _store!.Members[id] : [];
            return targetMethod?.Name switch
            {
                nameof(ILibraryCatalog.CountItemsAsync) => Task.FromResult((long)ids.Count),
                nameof(ILibraryCatalog.QueryItemsAsync) => Task.FromResult(new Page<LibraryItem>(
                    [.. ids.Select(i => new LibraryItem
                    {
                        Id = i,
                        DisplayName = "item",
                        Extension = ".jpg",
                        Storage = StoragePresence.Referenced,
                        Availability = AvailabilityStatus.Unknown,
                        AddedUtc = DateTimeOffset.UnixEpoch,
                        ModifiedUtc = DateTimeOffset.UnixEpoch,
                    })],
                    null)),
                _ => throw new NotSupportedException(targetMethod?.Name),
            };
        }
    }
}
