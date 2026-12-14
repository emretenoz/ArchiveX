using System.Globalization;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Settings;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>A change applied to every selected item (Phase 11).</summary>
public enum BatchAction
{
    Favorite,
    Unfavorite,
    AddTag,
    AddToCollection,
    RemoveFromCollection,
}

/// <summary>What the page asks before a batch action: the item count, the consequence, and whether it can be undone.</summary>
public sealed record BatchConfirmation(string Title, string Text, string Primary, bool IsReversible);

/// <summary>
/// Phase 11 interaction logic of the library page: list/grid layout, state kept across navigation, confirmations with the item
/// count, editing an item's name and description, copying paths, and drag and drop from File Explorer. Every catalog change goes
/// through the same Application services as before; nothing here touches files.
/// </summary>
public sealed partial class LibraryViewModel
{
    private const int MaxDescriptionLength = 4000;
    private const int MaxNameLength = 255;
    private const int MaxCopiedPaths = 1000;
    private IReadOnlyList<Guid> _restoredSelection = [];

    /// <summary>Grid (thumbnails) instead of the detailed list; stored in the settings file.</summary>
    [ObservableProperty]
    public partial bool IsGridView { get; set; }

    /// <summary>A search or filter narrows the list (the empty state then offers to clear them instead of importing).</summary>
    [ObservableProperty]
    public partial bool CanClearSearch { get; set; }

    /// <summary>Empty state "Clear search and filters": back to the destination's defaults.</summary>
    public void ClearSearchAndFilters()
    {
        _applying = true;
        try
        {
            SearchText = string.Empty;
        }
        finally
        {
            _applying = false;
        }

        _sortChosenByUser = false;
        ClearFilters();
    }

    /// <summary>Number of selected items (for commands and confirmations).</summary>
    public int SelectedCount => _selectedIds.Length;

    /// <summary>The first visible item when the view was left; the page scrolls back to it.</summary>
    public Guid? ScrollAnchor { get; private set; }

    partial void OnIsGridViewChanged(bool value)
    {
        var layout = value ? LibraryLayout.Grid : LibraryLayout.List;
        if (_settings.Current.LibraryLayout != layout)
        {
            _ = SaveLayoutAsync(layout);
        }
    }

    private async Task SaveLayoutAsync(LibraryLayout layout)
    {
        try
        {
            await _settings.UpdateAsync(s => s with { LibraryLayout = layout });
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            // The layout still applies for this session; only remembering it failed.
            _logger.LogWarning(ex, "The library layout preference could not be saved");
        }
    }

    // ================================================================== state across navigation

    /// <summary>Called by the page when it is left: remembers the query, selection and first visible item (not the rows).</summary>
    public void SaveViewState(Guid? anchorId)
    {
        _state.SaveLibrary(_scope.Parameter, new LibraryViewState(
            BuildQuery() with { Cursor = null },
            _sortChosenByUser,
            _selectedIds.Length > 0 ? _selectedIds : [.. _pendingSelection],
            anchorId,
            IsFilterPanelOpen,
            default));
    }

    /// <summary>Applies the remembered state of this destination, if any (inside <see cref="InitializeAsync"/>).</summary>
    private void RestoreViewState(LibraryScope scope)
    {
        ScrollAnchor = null;
        _restoredSelection = [];
        if (_state.GetLibrary(scope.Parameter) is not { } saved)
        {
            return;
        }

        ApplyQuery(saved.Query with { PageSize = _scopeDefaults.PageSize });
        _sortChosenByUser = saved.SortChosenByUser;
        IsFilterPanelOpen = saved.FilterPanelOpen;
        _restoredSelection = saved.SelectedIds;
        ScrollAnchor = saved.AnchorId;
    }

    private IReadOnlyList<Guid> TakeRestoredSelection()
    {
        var ids = _restoredSelection;
        _restoredSelection = [];
        return ids;
    }

    /// <summary>
    /// The row to scroll back to, loading at most <paramref name="maxPages"/> pages to find it (beyond that the list starts at
    /// the top: scrolling back must never mean reading a large part of a million-row catalog).
    /// </summary>
    public async Task<ItemRow?> FindScrollAnchorAsync(int maxPages = 5)
    {
        if (ScrollAnchor is not { } anchor)
        {
            return null;
        }

        ScrollAnchor = null;
        var items = Items;
        for (var page = 0; ; page++)
        {
            var row = items.FirstOrDefault(r => r.Id == anchor);
            if (row is not null || page >= maxPages || !items.HasMoreItems || !ReferenceEquals(items, Items))
            {
                return ReferenceEquals(items, Items) ? row : null;
            }

            await items.LoadNextPageAsync();
        }
    }

    /// <summary>Esc / "Clear selection": also stops re-selecting a remembered selection as pages load.</summary>
    public void ForgetSelection() => _pendingSelection.Clear();

    // ================================================================== batch confirmations

    /// <summary>
    /// The confirmation for <paramref name="action"/> on the current selection, or null when it affects one item or none
    /// (single-item changes are immediate and visible in place). Phase 11 rule: every batch action on more than one item shows
    /// the count first.
    /// </summary>
    public BatchConfirmation? DescribeBatch(BatchAction action, string? targetName = null)
    {
        var count = _selectedIds.Length;
        if (count <= 1)
        {
            return null;
        }

        var n = count.ToString("N0", CultureInfo.CurrentCulture);
        var target = UntrustedText.ForDisplay(targetName ?? string.Empty);
        return action switch
        {
            BatchAction.Favorite => new(_l.Format("Batch_FavoriteTitle", n), _l.GetString("Batch_FavoriteText"), _l.GetString("Batch_FavoritePrimary"), true),
            BatchAction.Unfavorite => new(_l.Format("Batch_UnfavoriteTitle", n), _l.GetString("Batch_FavoriteText"), _l.GetString("Batch_UnfavoritePrimary"), true),
            BatchAction.AddTag => new(_l.Format("Batch_TagTitle", n, target), _l.GetString("Batch_TagText"), _l.GetString("Batch_TagPrimary"), true),
            BatchAction.AddToCollection => new(_l.Format("Batch_CollectionTitle", n, target), _l.GetString("Batch_CollectionText"), _l.GetString("Batch_CollectionPrimary"), true),
            BatchAction.RemoveFromCollection => new(_l.Format("Batch_RemoveFromCollectionTitle", n, target), _l.GetString("Batch_RemoveFromCollectionText"), _l.GetString("Batch_RemoveFromCollectionPrimary"), true),
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
    }

    /// <summary>Name of the collection this view shows (for the "remove from this collection" confirmation).</summary>
    public string ScopeName => Title;

    // ================================================================== edit name and description

    /// <summary>Current name and description of the single selected item, for the edit dialog.</summary>
    public async Task<(string Name, string Description)?> GetEditableDetailsAsync()
    {
        if (SelectedId is not { } id)
        {
            return null;
        }

        try
        {
            var item = await _catalog.GetItemAsync(id);
            return item is null ? null : (item.DisplayName, item.Description ?? string.Empty);
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
    }

    /// <summary>
    /// Renames the item in ArchiveX and sets its description. Only catalog data changes: the file on disk keeps its name.
    /// </summary>
    /// <returns>False when nothing was saved (invalid input or an error, shown as a message).</returns>
    public async Task<bool> SaveDetailsAsync(string name, string? description)
    {
        if (SelectedId is not { } id)
        {
            return false;
        }

        name = (name ?? string.Empty).Trim();
        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            ShowMessage(NoticeSeverity.Warning, _l.Format("EditDetails_NameInvalid", MaxNameLength));
            return false;
        }

        if (description is { Length: > MaxDescriptionLength })
        {
            ShowMessage(NoticeSeverity.Warning, _l.Format("EditDetails_DescriptionTooLong", MaxDescriptionLength));
            return false;
        }

        try
        {
            var item = await _catalog.GetItemAsync(id);
            if (item is null)
            {
                ShowMessage(NoticeSeverity.Warning, _l.GetString("Error_NotFound"));
                return false;
            }

            if (!string.Equals(item.DisplayName, name, StringComparison.Ordinal))
            {
                await _catalog.RenameAsync(id, name);
            }

            if (!string.Equals(item.Description, description, StringComparison.Ordinal))
            {
                await _catalog.SetDescriptionAsync(id, description);
            }

            foreach (var row in Items.Where(r => r.Id == id))
            {
                row.Name = UntrustedText.ForDisplay(name);
            }

            ShowMessage(NoticeSeverity.Success, _l.GetString("EditDetails_Saved"));
            if (SelectedId == id)
            {
                await LoadDetailsAsync(id);
            }

            return true;
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            _logger.LogWarning(ex, "Saving item details failed");
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return false;
        }
    }

    // ================================================================== copy

    /// <summary>
    /// Ctrl+C: one line per selected item — its referenced path when it has an available one, otherwise its name (the vault's
    /// internal blob path is not handed out). Null when nothing is selected.
    /// </summary>
    public async Task<string?> GetCopyTextAsync()
    {
        var ids = _selectedIds.Take(MaxCopiedPaths).ToArray();
        if (ids.Length == 0)
        {
            return null;
        }

        try
        {
            var lines = new List<string>(ids.Length);
            foreach (var id in ids)
            {
                var locations = await _catalog.GetLocationsAsync(id);
                var path = locations.FirstOrDefault(l => l.Kind == StorageKind.Referenced && l.Availability == AvailabilityStatus.Available)?.Path
                    ?? locations.FirstOrDefault(l => l.Kind == StorageKind.Referenced)?.Path;
                lines.Add(path ?? Items.FirstOrDefault(r => r.Id == id)?.Name ?? string.Empty);
            }

            ShowMessage(NoticeSeverity.Success, _l.Format("Library_Copied", lines.Count.ToString("N0", CultureInfo.CurrentCulture)));
            return string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex) when (ErrorText.IsOperational(ex))
        {
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
    }

    // ================================================================== drag and drop

    /// <summary>Sorts dropped paths off the UI thread (attributes only).</summary>
    public static Task<DropPlan> PlanDropAsync(IReadOnlyList<string> paths) => Task.Run(() => DropImportPlanner.Plan(paths));

    /// <summary>The confirmation for importing the dropped files, or null when there are none.</summary>
    public BatchConfirmation? DescribeDropImport(DropPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Files.Count == 0)
        {
            return null;
        }

        var text = _l.GetString("Drop_ImportText");
        if (plan.Rejected.Count > 0)
        {
            text += Environment.NewLine + Environment.NewLine + DescribeRejected(plan);
        }

        return new(_l.Format("Drop_ImportTitle", plan.Files.Count.ToString("N0", CultureInfo.CurrentCulture)), text, _l.GetString("Drop_ImportPrimary"), false);
    }

    /// <summary>The confirmation for registering the dropped folders as referenced folders, or null when there are none.</summary>
    public BatchConfirmation? DescribeDropFolders(DropPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Folders.Count == 0)
        {
            return null;
        }

        var names = string.Join(Environment.NewLine, plan.Folders.Take(5).Select(f => "• " + UntrustedText.ForDisplay(f, 260)));
        if (plan.Folders.Count > 5)
        {
            names += Environment.NewLine + "…";
        }

        return new(_l.Format("Drop_FoldersTitle", plan.Folders.Count.ToString("N0", CultureInfo.CurrentCulture)),
            _l.GetString("Drop_FoldersText") + Environment.NewLine + Environment.NewLine + names, _l.GetString("Drop_FoldersPrimary"), true);
    }

    /// <summary>A message for a drop that has nothing usable (everything rejected or nothing dropped).</summary>
    public void ReportUnusableDrop(DropPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ShowMessage(NoticeSeverity.Warning, plan.Rejected.Count == 0 ? _l.GetString("Drop_Nothing") : DescribeRejected(plan));
    }

    private string DescribeRejected(DropPlan plan)
    {
        if (plan.Rejected.Any(r => r.Reason == DropRejection.TooMany))
        {
            return _l.Format("Drop_TooMany", DropImportPlanner.MaxEntries.ToString("N0", CultureInfo.CurrentCulture));
        }

        var reasons = plan.Rejected.GroupBy(r => r.Reason).Select(g => _l.Format("DropRejection_" + g.Key, g.Count().ToString("N0", CultureInfo.CurrentCulture)));
        return _l.GetString("Drop_SkippedIntro") + " " + string.Join(" ", reasons);
    }

    /// <summary>
    /// Registers dropped folders as referenced folders through the source service (which validates each path, Phase 9) and
    /// queues a scan for each. Files in those folders are never changed.
    /// </summary>
    public async Task RegisterFoldersAsync(IReadOnlyList<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var registered = new List<string>();
        var failed = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                var source = await _sources.RegisterAsync(folder);
                await _scheduler.EnqueueAsync(JobRequests.Scan(source.Id, source.DisplayName));
                registered.Add(UntrustedText.ForDisplay(source.DisplayName));
            }
            catch (Exception ex) when (ErrorText.IsOperational(ex))
            {
                _logger.LogWarning(ex, "Registering a dropped folder failed");
                failed.Add(UntrustedText.ForDisplay(Path.GetFileName(folder.TrimEnd('\\'))) + ": " + ErrorText.Describe(ex, _l));
            }
        }

        // Partial success is reported as such, never as full success.
        var message = registered.Count > 0
            // ADR-165: dropped folders are added without the question the Add button asks, so the defaults are said here.
            ? _l.Format("Drop_FoldersRegistered", string.Join(", ", registered)) + " " + _l.GetString("Drop_DefaultExclusions")
            : string.Empty;
        if (failed.Count > 0)
        {
            message = (message.Length > 0 ? message + Environment.NewLine : string.Empty) + string.Join(Environment.NewLine, failed.Take(5));
        }

        ShowMessage(failed.Count == 0 ? NoticeSeverity.Success : registered.Count > 0 ? NoticeSeverity.Warning : NoticeSeverity.Error, message);
        await ReloadOptionsAsync();
    }

    // ================================================================== context menu capabilities

    /// <summary>What the single selected item allows (the page enables menu entries from this; the actions decide again).</summary>
    public bool CanShowInFolder => HasSingleSelection && SelectedReferencedPath is not null;

    /// <summary>Selects File Explorer's view of the single selected referenced file (path re-checked by <see cref="ExternalOpen"/>).</summary>
    public string? SelectedFolderTarget => HasSingleSelection ? SelectedReferencedPath : null;
}
