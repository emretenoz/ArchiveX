using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Organization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>A node of the collection tree.</summary>
public sealed partial class CollectionNode : ObservableObject
{
    public required Guid Id { get; init; }

    public Guid? ParentId { get; init; }

    public required string Name { get; init; }

    public bool IsSmart { get; init; }

    public string Glyph => IsSmart ? "" : "";

    public required string CountText { get; init; }

    public ObservableCollection<CollectionNode> Children { get; } = [];

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;
}

/// <summary>Collections: the tree of manual and smart collections, with create, rename, move and delete.</summary>
public sealed partial class CollectionsViewModel : ObservableObject
{
    private readonly ICollectionService _collections;
    private readonly ILibraryCatalog _catalog;
    private readonly CollectionTransferService _transfers;
    private readonly ILocalizer _l;
    private readonly ILogger<CollectionsViewModel> _logger;
    private IReadOnlyList<LibraryCollection> _all = [];

    public CollectionsViewModel(
        ICollectionService collections,
        ILibraryCatalog catalog,
        CollectionTransferService transfers,
        ILocalizer localizer,
        ILogger<CollectionsViewModel> logger)
    {
        _collections = collections;
        _catalog = catalog;
        _transfers = transfers;
        _l = localizer;
        _logger = logger;
    }

    public ObservableCollection<CollectionNode> Roots { get; } = [];

    [ObservableProperty]
    public partial CollectionNode? Selected { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string CountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnSelectedChanged(CollectionNode? value) => HasSelection = value is not null;

    public async Task LoadAsync()
    {
        try
        {
            var selectedId = Selected?.Id;
            var expanded = AllNodes(Roots).Where(n => !n.IsExpanded).Select(n => n.Id).ToHashSet();
            _all = await _collections.ListAllAsync();
            var members = await _collections.CountMembersAsync();

            var nodes = new Dictionary<Guid, CollectionNode>();
            foreach (var entry in CollectionTree.Flatten(_all))
            {
                var c = entry.Collection;
                long count;
                if (c.IsSmart)
                {
                    count = await CountSmartAsync(c.Id);
                }
                else
                {
                    count = members.TryGetValue(c.Id, out var n) ? n : 0;
                }

                var node = new CollectionNode
                {
                    Id = c.Id,
                    ParentId = c.ParentId,
                    Name = c.Name,
                    IsSmart = c.IsSmart,
                    CountText = count < 0 ? _l.GetString("Collections_FilterInvalid") : _l.Format("Library_Count", count.ToString("N0", CultureInfo.CurrentCulture)),
                    IsExpanded = !expanded.Contains(c.Id),
                };
                nodes[c.Id] = node;
            }

            Roots.Clear();
            foreach (var node in nodes.Values)
            {
                if (node.ParentId is { } parent && nodes.TryGetValue(parent, out var parentNode))
                {
                    parentNode.Children.Add(node);
                }
                else
                {
                    Roots.Add(node);
                }
            }

            IsEmpty = Roots.Count == 0;
            CountText = _l.Format("Collections_Count", _all.Count.ToString("N0", CultureInfo.CurrentCulture));
            Selected = selectedId is { } id && nodes.TryGetValue(id, out var again) ? again : null;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        }
    }

    /// <summary>Number of matching items, or -1 when the stored filter cannot be read.</summary>
    private async Task<long> CountSmartAsync(Guid id)
    {
        try
        {
            var filter = await _collections.GetSmartFilterAsync(id);
            return filter is null ? 0 : await _catalog.CountItemsAsync(filter);
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(ex, "Smart collection {Id} has an unreadable filter", id);
            return -1;
        }
    }

    public Task CreateAsync(string name, bool asChildOfSelected) => RunAsync(async () =>
    {
        var parent = asChildOfSelected ? Selected?.Id : null;
        var created = await _collections.CreateAsync(name, parent);
        Show(NoticeSeverity.Success, _l.Format("Collections_Created", created.Name));
        await LoadAsync();
        Selected = AllNodes(Roots).FirstOrDefault(n => n.Id == created.Id);
    });

    public Task RenameSelectedAsync(string name) => Selected is not { } node ? Task.CompletedTask : RunAsync(async () =>
    {
        await _collections.RenameAsync(node.Id, name);
        await LoadAsync();
    });

    public Task MoveSelectedAsync(Guid? newParentId) => Selected is not { } node ? Task.CompletedTask : RunAsync(async () =>
    {
        await _collections.MoveAsync(node.Id, newParentId);
        await LoadAsync();
    });

    public Task DeleteSelectedAsync() => Selected is not { } node ? Task.CompletedTask : RunAsync(async () =>
    {
        await _collections.DeleteAsync(node.Id);
        Selected = null;
        Show(NoticeSeverity.Success, _l.Format("Collections_Deleted", node.Name));
        await LoadAsync();
    });

    /// <summary>Possible new parents for the selected collection: top level plus every collection outside its own subtree.</summary>
    public IReadOnlyList<FilterOption> MoveTargets()
    {
        if (Selected is not { } node)
        {
            return [];
        }

        var excluded = CollectionTree.SelfAndDescendants(_all, node.Id);
        return
        [
            new FilterOption(null, _l.GetString("Collections_TopLevel")),
            .. CollectionTree.Flatten(_all)
                .Where(e => !excluded.Contains(e.Collection.Id))
                .Select(e => new FilterOption(e.Collection.Id, new string(' ', e.Depth * 4) + e.Collection.Name)),
        ];
    }

    public bool SelectedHasChildren => Selected?.Children.Count > 0;

    /// <summary>Phase 20 completion (ADR-166): manual collections other than the selected one, as targets for its members.</summary>
    public IReadOnlyList<FilterOption> TransferTargets()
    {
        if (Selected is not { } node)
        {
            return [];
        }

        return CollectionTree.Flatten(_all)
            .Where(e => e.Collection.Id != node.Id && !e.Collection.IsSmart)
            .Select(e => new FilterOption(e.Collection.Id, new string(' ', e.Depth * 4) + e.Collection.Name))
            .ToList();
    }

    /// <summary>
    /// Copies or moves the selected collection's members to <paramref name="targetId"/> (memberships only; no file is copied, moved or
    /// deleted). A smart collection can only be copied: its current matches become members of the target.
    /// </summary>
    public async Task TransferSelectedAsync(Guid targetId, CollectionTransferMode mode)
    {
        if (Selected is not { } node)
        {
            return;
        }

        var target = _all.FirstOrDefault(c => c.Id == targetId);
        try
        {
            var result = await _transfers.TransferAllAsync(node.Id, targetId, mode);
            var key = (mode, result.Considered) switch
            {
                (_, 0) => "Collections_TransferNothing",
                (CollectionTransferMode.Move, _) => "Collections_TransferMoved",
                _ => "Collections_TransferCopied",
            };
            Show(NoticeSeverity.Success, _l.Format(
                key,
                result.Considered.ToString("N0", CultureInfo.CurrentCulture),
                target?.Name ?? string.Empty,
                result.Added.ToString("N0", CultureInfo.CurrentCulture),
                node.Name));
            await LoadAsync();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogWarning(ex, "Collection transfer failed");
            Show(NoticeSeverity.Error, ex is CatalogConflictException
                ? _l.GetString(node.IsSmart && mode == CollectionTransferMode.Move ? "Collections_TransferSmartMove" : "Collections_TransferRefused")
                : ErrorText.Describe(ex, _l));
            await LoadAsync();
        }
    }

    public void ReportError(string message) => Show(NoticeSeverity.Error, message);

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogWarning(ex, "Collection action failed");
            Show(NoticeSeverity.Error, ex switch
            {
                CollectionCycleException => _l.GetString("Collections_CycleError"),
                CatalogConflictException => _l.GetString("Collections_HasChildrenError"),
                _ => ErrorText.Describe(ex, _l),
            });
        }
    }

    private static IEnumerable<CollectionNode> AllNodes(IEnumerable<CollectionNode> nodes) =>
        nodes.SelectMany(n => AllNodes(n.Children).Prepend(n));

    private static bool IsExpected(Exception ex) =>
        ex is DbException or InvalidOperationException or CatalogException or ArgumentException or FormatException or IOException;

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}

/// <summary>One tag in the tag list.</summary>
public sealed record TagRow(Guid Id, string Name, string? Color, string CountText);

/// <summary>Tags: create, rename, recolor and delete. Deleting a tag never deletes items.</summary>
public sealed partial class TagsViewModel : ObservableObject
{
    private readonly ITagService _tags;
    private readonly ILocalizer _l;
    private readonly ILogger<TagsViewModel> _logger;

    public TagsViewModel(ITagService tags, ILocalizer localizer, ILogger<TagsViewModel> logger)
    {
        _tags = tags;
        _l = localizer;
        _logger = logger;
    }

    public ObservableCollection<TagRow> Tags { get; } = [];

    [ObservableProperty]
    public partial TagRow? Selected { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string CountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnSelectedChanged(TagRow? value) => HasSelection = value is not null;

    public async Task LoadAsync()
    {
        try
        {
            var selectedId = Selected?.Id;
            var list = await _tags.ListAsync();
            var counts = await _tags.CountItemsAsync();
            Tags.Clear();
            foreach (var tag in list)
            {
                var count = counts.TryGetValue(tag.Id, out var n) ? n : 0;
                Tags.Add(new TagRow(tag.Id, tag.Name, tag.Color, _l.Format("Library_Count", count.ToString("N0", CultureInfo.CurrentCulture))));
            }

            IsEmpty = Tags.Count == 0;
            CountText = _l.Format("Tags_Count", Tags.Count.ToString("N0", CultureInfo.CurrentCulture));
            Selected = Tags.FirstOrDefault(t => t.Id == selectedId);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Show(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        }
    }

    public Task CreateAsync(string name, string? color) => RunAsync(async () =>
    {
        var tag = await _tags.CreateAsync(name, color);
        Show(NoticeSeverity.Success, _l.Format("Tags_Created", tag.Name));
        await LoadAsync();
        Selected = Tags.FirstOrDefault(t => t.Id == tag.Id);
    });

    public Task UpdateSelectedAsync(string name, string? color) => Selected is not { } row ? Task.CompletedTask : RunAsync(async () =>
    {
        if (!string.Equals(name, row.Name, StringComparison.Ordinal))
        {
            await _tags.RenameAsync(row.Id, name);
        }

        if (!string.Equals(color, row.Color, StringComparison.OrdinalIgnoreCase))
        {
            await _tags.SetColorAsync(row.Id, color);
        }

        await LoadAsync();
    });

    public Task DeleteSelectedAsync() => Selected is not { } row ? Task.CompletedTask : RunAsync(async () =>
    {
        await _tags.DeleteAsync(row.Id);
        Selected = null;
        Show(NoticeSeverity.Success, _l.Format("Tags_Deleted", row.Name));
        await LoadAsync();
    });

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogWarning(ex, "Tag action failed");
            Show(NoticeSeverity.Error, ex is CatalogConflictException ? _l.GetString("Tags_DuplicateName") : ErrorText.Describe(ex, _l));
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is DbException or InvalidOperationException or CatalogException or ArgumentException or IOException;

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
