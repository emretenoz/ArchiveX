using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.Application.Search;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Organization;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// The library list used by All Files, Managed Archive, Favorites, Recent and the views of one collection or
/// tag: always-visible search, optional filter panel, sorting, a paged virtualized list, details with physical
/// locations, tags, collections and favorites, bulk actions on a multi-selection, and managed import.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The search-delay and refresh CancellationTokenSources are replaced and disposed on every new operation. Making transient view models IDisposable would make the DI root container retain them.")]
public sealed partial class LibraryViewModel : ObservableObject
{
    private const int PageSize = 200;
    private const long MiB = 1024L * 1024;
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(250);

    // Sort combo order.
    private const int SortRelevance = 0;
    private const int SortName = 1;
    private const int SortAdded = 2;
    private const int SortSize = 3;

    private readonly ILibraryCatalog _catalog;
    private readonly ICollectionService _collections;
    private readonly ITagService _tags;
    private readonly ISourceService _sources;
    private readonly IJobScheduler _scheduler;
    private readonly IJobStore _jobStore;
    private readonly IManagedStorageLocation _vault;
    private readonly ILocalizer _l;
    private readonly IAnnouncer _announcer;
    private readonly ILogger<LibraryViewModel> _logger;
    private readonly IThumbnailService _thumbnails;
    private readonly IImageFactory _images;
    private readonly IUiDispatcher _dispatcher;
    private readonly IIncrementalCollectionFactory _lists;
    private readonly ISettingsService _settings;
    private readonly NavigationStateStore _state;
    private Guid? _importJobId;
    private CancellationTokenSource? _searchDelayCts;
    private CancellationTokenSource? _refreshCts;
    private LibraryScope _scope = new(LibraryScopeKind.Section, NavigationKeys.AllFiles);
    private ItemQuery _scopeDefaults = new();
    private Guid[] _selectedIds = [];
    private bool _applying;
    private bool _sortChosenByUser;
    private int _generation;

    public LibraryViewModel(
        ILibraryCatalog catalog,
        ICollectionService collections,
        ITagService tags,
        ISourceService sources,
        IJobScheduler scheduler,
        IJobStore jobStore,
        IManagedStorageLocation vault,
        ILocalizer localizer,
        ILogger<LibraryViewModel> logger,
        IPreviewService preview,
        IThumbnailService thumbnails,
        PreviewViewModel previewViewModel,
        IImageFactory images,
        IUiDispatcher dispatcher,
        IIncrementalCollectionFactory lists,
        ISettingsService settings,
        NavigationStateStore state,
        IMatchExplainer explainer,
        ISimilarItemsService similar,
        ArchiveX.Application.Media.IMediaCatalog media,
        IAnnouncer announcer)
    {
        _announcer = announcer;
        _catalog = catalog;
        _collections = collections;
        _tags = tags;
        _sources = sources;
        _scheduler = scheduler;
        _jobStore = jobStore;
        _vault = vault;
        _l = localizer;
        _logger = logger;
        _thumbnails = thumbnails;
        _images = images;
        _dispatcher = dispatcher;
        _lists = lists;
        _settings = settings;
        _state = state;
        _explainer = explainer;
        _similar = similar;
        _media = media;
        IsGridView = settings.Current.LibraryLayout == LibraryLayout.Grid;
        Preview = previewViewModel;
        Details = new ItemDetailsPreview(preview, thumbnails, images, localizer, logger, media);
        Items = CreateCollection(new ItemQuery { PageSize = PageSize });

        Sizes =
        [
            new(_l.GetString("Filter_SizeAny"), null, null),
            new(_l.GetString("Filter_SizeUnder1MB"), null, 1 * MiB),
            new(_l.GetString("Filter_Size1To10MB"), 1 * MiB, 10 * MiB),
            new(_l.GetString("Filter_Size10To100MB"), 10 * MiB, 100 * MiB),
            new(_l.GetString("Filter_Size100MBTo1GB"), 100 * MiB, 1024 * MiB),
            new(_l.GetString("Filter_SizeOver1GB"), 1024 * MiB, null),
        ];
        Dates =
        [
            new(_l.GetString("Filter_DateAny"), null),
            new(_l.GetString("Filter_DateLast7"), 7),
            new(_l.GetString("Filter_DateLast30"), 30),
            new(_l.GetString("Filter_DateLastYear"), 365),
            new(_l.GetString("Filter_DateCustom"), null, IsCustom: true),
        ];
        SelectedSize = Sizes[0];
        SelectedDate = Dates[0];
    }

    // ------------------------------------------------------------------ list

    [ObservableProperty]
    public partial IncrementalCollection<ItemRow> Items { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string EmptyTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EmptyText { get; set; } = string.Empty;

    // ------------------------------------------------------------------ search and filters

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsFilterPanelOpen { get; set; }

    /// <summary>0 any, then <see cref="FileKind"/> Image, Video, Audio, Document, Archive, Other.</summary>
    [ObservableProperty]
    public partial int KindIndex { get; set; }

    /// <summary>0 any storage, 1 managed, 2 referenced.</summary>
    [ObservableProperty]
    public partial int FilterIndex { get; set; }

    public ObservableCollection<SizeOption> Sizes { get; }

    [ObservableProperty]
    public partial SizeOption? SelectedSize { get; set; }

    public ObservableCollection<DateOption> Dates { get; }

    [ObservableProperty]
    public partial DateOption? SelectedDate { get; set; }

    [ObservableProperty]
    public partial bool IsCustomDate { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? CustomFrom { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset? CustomTo { get; set; }

    public ObservableCollection<FilterOption> SourceOptions { get; } = [];

    [ObservableProperty]
    public partial FilterOption? SelectedSource { get; set; }

    public ObservableCollection<FilterOption> TagOptions { get; } = [];

    [ObservableProperty]
    public partial FilterOption? SelectedTag { get; set; }

    public ObservableCollection<FilterOption> CollectionOptions { get; } = [];

    [ObservableProperty]
    public partial FilterOption? SelectedCollection { get; set; }

    [ObservableProperty]
    public partial bool IncludeSubcollections { get; set; }

    [ObservableProperty]
    public partial bool FavoritesOnly { get; set; }

    [ObservableProperty]
    public partial int SortIndex { get; set; } = SortName;

    [ObservableProperty]
    public partial bool Descending { get; set; }

    [ObservableProperty]
    public partial bool CanChangeDirection { get; set; } = true;

    [ObservableProperty]
    public partial int ActiveFilterCount { get; set; }

    [ObservableProperty]
    public partial bool HasActiveFilters { get; set; }

    [ObservableProperty]
    public partial string FilterButtonText { get; set; } = string.Empty;

    /// <summary>True while viewing a smart collection: the current filter can be saved back into it.</summary>
    [ObservableProperty]
    public partial bool IsSmartScope { get; set; }

    /// <summary>True while viewing a manual collection: selected items can be removed from it.</summary>
    [ObservableProperty]
    public partial bool IsCollectionScope { get; set; }

    /// <summary>Tags available for assignment (for the "Add tag" menu).</summary>
    public IReadOnlyList<Tag> AllTags { get; private set; } = [];

    /// <summary>Manual collections, indented by depth (for the "Add to collection" menu).</summary>
    public IReadOnlyList<FilterOption> ManualCollections { get; private set; } = [];

    // ------------------------------------------------------------------ selection and details

    /// <summary>Thumbnail, content facts and preview capability of the single selected item.</summary>
    public ItemDetailsPreview Details { get; }

    /// <summary>The full preview shown over the page.</summary>
    public PreviewViewModel Preview { get; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial bool HasSingleSelection { get; set; }

    [ObservableProperty]
    public partial bool HasMultiSelection { get; set; }

    /// <summary>Phase 19: exactly two items are selected (Compare is offered).</summary>
    [ObservableProperty]
    public partial bool IsPairSelected { get; set; }

    [ObservableProperty]
    public partial string SelectionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool SelectedHasDescription { get; set; }

    [ObservableProperty]
    public partial bool SelectedIsFavorite { get; set; }

    [ObservableProperty]
    public partial bool CanCopyToVault { get; set; }

    public ObservableCollection<LocationRow> Locations { get; } = [];

    public ObservableCollection<TagChip> SelectedTags { get; } = [];

    public ObservableCollection<CollectionChip> SelectedCollections { get; } = [];

    [ObservableProperty]
    public partial bool SelectedHasTags { get; set; }

    [ObservableProperty]
    public partial bool SelectedHasCollections { get; set; }

    // ------------------------------------------------------------------ import and messages

    [ObservableProperty]
    public partial bool IsImporting { get; set; }

    [ObservableProperty]
    public partial double ImportProgress { get; set; }

    [ObservableProperty]
    public partial string ImportStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    private Guid? SelectedId => _selectedIds.Length == 1 ? _selectedIds[0] : null;

    private string? SelectedReferencedPath { get; set; }

    // ================================================================== initialization

    public async Task InitializeAsync(LibraryScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _scope = scope;
        _applying = true;
        try
        {
            await LoadOptionsAsync();
            IsSmartScope = false;
            IsCollectionScope = false;
            Subtitle = string.Empty;

            ItemQuery defaults;
            switch (scope.Kind)
            {
                case LibraryScopeKind.Collection when scope.Id is { } collectionId:
                {
                    var collection = await _collections.GetAsync(collectionId);
                    if (collection is null)
                    {
                        Title = _l.GetString("Library_ScopeMissing");
                        defaults = new ItemQuery { CollectionId = collectionId };
                        break;
                    }

                    Title = Domain.Search.UntrustedText.ForDisplay(collection.Name);
                    if (collection.IsSmart)
                    {
                        IsSmartScope = true;
                        Subtitle = _l.GetString("Library_SmartSubtitle");
                        defaults = await _collections.GetSmartFilterAsync(collectionId) ?? new ItemQuery();
                    }
                    else
                    {
                        IsCollectionScope = true;
                        Subtitle = collection.Description ?? _l.GetString("Library_CollectionSubtitle");
                        defaults = new ItemQuery { CollectionId = collectionId };
                    }

                    break;
                }

                case LibraryScopeKind.Tag when scope.Id is { } tagId:
                {
                    var tag = AllTags.FirstOrDefault(t => t.Id == tagId);
                    Title = tag is null ? _l.GetString("Library_ScopeMissing") : Domain.Search.UntrustedText.ForDisplay(tag.Name);
                    Subtitle = _l.GetString("Library_TagSubtitle");
                    defaults = new ItemQuery { TagId = tagId };
                    break;
                }

                default:
                    Title = _l.GetString($"Nav_{scope.Section}/Content");
                    defaults = scope.Section switch
                    {
                        NavigationKeys.Managed => new ItemQuery { Storage = StoragePresence.Managed },
                        NavigationKeys.Favorites => new ItemQuery { FavoritesOnly = true },
                        NavigationKeys.Recent => new ItemQuery { Sort = ItemSortField.Added, Descending = true },
                        _ => new ItemQuery(),
                    };
                    break;
            }

            _scopeDefaults = defaults;
            _sortChosenByUser = false;
            ApplyQuery(defaults);
            RestoreViewState(scope);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            ShowMessage(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        }
        finally
        {
            _applying = false;
        }

        await RefreshAsync();
    }

    /// <summary>Reloads the source, tag and collection lists used by the filters and menus.</summary>
    private async Task LoadOptionsAsync()
    {
        var sources = await _sources.ListSourcesAsync(); // names only: counting a large source takes seconds (Phase 11)
        AllTags = await _tags.ListAsync();
        var collections = await _collections.ListAllAsync();
        _collectionNames = collections.ToDictionary(c => c.Id, c => c.Name);

        Replace(SourceOptions, [new FilterOption(null, _l.GetString("Filter_SourceAny")), .. sources.Select(s => new FilterOption(s.Id, s.DisplayName))]);
        Replace(TagOptions, [new FilterOption(null, _l.GetString("Filter_TagAny")), .. AllTags.Select(t => new FilterOption(t.Id, t.Name))]);

        ManualCollections = CollectionTree.Flatten(collections.Where(c => !c.IsSmart).ToList())
            .Select(n => new FilterOption(n.Collection.Id, new string(' ', n.Depth * 4) + n.Collection.Name))
            .ToList();
        Replace(CollectionOptions, [new FilterOption(null, _l.GetString("Filter_CollectionAny")), .. ManualCollections]);
    }

    /// <summary>Re-reads tags and collections after they changed elsewhere, keeping the current filter.</summary>
    public async Task ReloadOptionsAsync()
    {
        var query = BuildQuery();
        _applying = true;
        try
        {
            await LoadOptionsAsync();
            ApplyQuery(query);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            _applying = false;
        }
    }

    // ================================================================== query <-> UI

    /// <summary>The query the current UI state describes (without paging).</summary>
    public ItemQuery BuildQuery()
    {
        DateTimeOffset? from = null, before = null;
        int? days = null;
        if (SelectedDate is { IsCustom: true })
        {
            var start = CustomFrom?.Date;
            var end = CustomTo?.Date;
            if (start is not null && end is not null && start > end)
            {
                (start, end) = (end, start);
            }

            from = start is { } s ? LocalMidnight(s) : null;
            before = end is { } e ? LocalMidnight(e.AddDays(1)) : null;
        }
        else
        {
            days = SelectedDate?.Days;
        }

        var sort = SortIndex switch
        {
            SortRelevance => ItemSortField.Relevance,
            SortAdded => ItemSortField.Added,
            SortSize => ItemSortField.Size,
            _ => ItemSortField.Name,
        };

        return new ItemQuery
        {
            Text = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
            Storage = FilterIndex switch
            {
                1 => StoragePresence.Managed,
                2 => StoragePresence.Referenced,
                _ => StoragePresence.None,
            },
            FavoritesOnly = FavoritesOnly,
            Kind = KindIndex is >= 1 and <= 6 ? KindFromIndex(KindIndex) : null,
            MinSizeBytes = SelectedSize?.Min,
            MaxSizeBytes = SelectedSize?.Max,
            AddedWithinDays = days,
            AddedFromUtc = from,
            AddedBeforeUtc = before,
            SourceId = SelectedSource?.Id,
            TagId = SelectedTag?.Id,
            CollectionId = SelectedCollection?.Id,
            IncludeSubcollections = SelectedCollection?.Id is not null && IncludeSubcollections,
            Where = _advanced,
            Sort = sort,
            Descending = sort != ItemSortField.Relevance && Descending,
            PageSize = PageSize,
        };
    }

    /// <summary>Shows <paramref name="query"/> in the controls. Values without a preset get their own entry.</summary>
    private void ApplyQuery(ItemQuery query)
    {
        SearchText = query.Text ?? string.Empty;
        FilterIndex = query.Storage switch
        {
            StoragePresence.Managed => 1,
            StoragePresence.Referenced => 2,
            _ => 0,
        };
        FavoritesOnly = query.FavoritesOnly;
        KindIndex = query.Kind is { } kind ? IndexFromKind(kind) : 0;

        SelectedSize = Sizes.FirstOrDefault(s => s.Min == query.MinSizeBytes && s.Max == query.MaxSizeBytes)
            ?? AddOption(Sizes, new SizeOption(SizeLabel(query.MinSizeBytes, query.MaxSizeBytes), query.MinSizeBytes, query.MaxSizeBytes));

        if (query.AddedFromUtc is not null || query.AddedBeforeUtc is not null)
        {
            SelectedDate = Dates.First(d => d.IsCustom);
            CustomFrom = query.AddedFromUtc?.ToLocalTime();
            CustomTo = query.AddedBeforeUtc?.ToLocalTime().AddDays(-1);
        }
        else
        {
            SelectedDate = Dates.FirstOrDefault(d => !d.IsCustom && d.Days == query.AddedWithinDays)
                ?? AddOption(Dates, new DateOption(_l.Format("Filter_DateLastDays", query.AddedWithinDays!.Value), query.AddedWithinDays));
            CustomFrom = null;
            CustomTo = null;
        }

        SelectedSource = Pick(SourceOptions, query.SourceId);
        SelectedTag = Pick(TagOptions, query.TagId);
        SelectedCollection = Pick(CollectionOptions, query.CollectionId);
        IncludeSubcollections = query.IncludeSubcollections;
        ShowAdvanced(query.Where);

        SortIndex = query.Sort switch
        {
            ItemSortField.Relevance => SortRelevance,
            ItemSortField.Added => SortAdded,
            ItemSortField.Size => SortSize,
            _ => SortName,
        };
        Descending = query.Descending;
        UpdateDerivedState();
    }

    public void ClearFilters()
    {
        _applying = true;
        try
        {
            var text = SearchText;
            ApplyQuery(_scopeDefaults with { Text = text });
            if (!string.IsNullOrWhiteSpace(text) && !_sortChosenByUser)
            {
                SortIndex = SortRelevance;
            }
        }
        finally
        {
            _applying = false;
        }

        _ = RefreshAsync();
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_applying)
        {
            return;
        }

        // Best match first while searching, unless the user picked an order.
        var hasText = !string.IsNullOrWhiteSpace(value);
        if (!_sortChosenByUser)
        {
            var target = hasText ? SortRelevance : IndexOfSort(_scopeDefaults.Sort);
            if (SortIndex != target)
            {
                _applying = true;
                SortIndex = target;
                _applying = false;
            }
        }

        _ = DelayedRefreshAsync();
    }

    partial void OnKindIndexChanged(int value) => OnFilterChanged();

    partial void OnFilterIndexChanged(int value) => OnFilterChanged();

    partial void OnSelectedSizeChanged(SizeOption? value) => OnFilterChanged();

    partial void OnSelectedDateChanged(DateOption? value)
    {
        IsCustomDate = value is { IsCustom: true };
        OnFilterChanged();
    }

    partial void OnCustomFromChanged(DateTimeOffset? value) => OnFilterChanged();

    partial void OnCustomToChanged(DateTimeOffset? value) => OnFilterChanged();

    partial void OnSelectedSourceChanged(FilterOption? value) => OnFilterChanged();

    partial void OnSelectedTagChanged(FilterOption? value) => OnFilterChanged();

    partial void OnSelectedCollectionChanged(FilterOption? value) => OnFilterChanged();

    partial void OnIncludeSubcollectionsChanged(bool value) => OnFilterChanged();

    partial void OnFavoritesOnlyChanged(bool value) => OnFilterChanged();

    partial void OnSortIndexChanged(int value)
    {
        if (!_applying)
        {
            _sortChosenByUser = true;
        }

        CanChangeDirection = value != SortRelevance;
        OnFilterChanged();
    }

    partial void OnDescendingChanged(bool value) => OnFilterChanged();

    private void OnFilterChanged()
    {
        if (_applying)
        {
            return;
        }

        UpdateDerivedState();
        _ = RefreshAsync();
    }

    private async Task DelayedRefreshAsync()
    {
        _searchDelayCts?.Cancel();
        _searchDelayCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchDelayCts = cts;
        try
        {
            await Task.Delay(SearchDelay, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        UpdateDerivedState();
        await RefreshAsync();
    }

    /// <summary>Applies the search text immediately (Enter in the search box).</summary>
    public Task SearchNowAsync()
    {
        _searchDelayCts?.Cancel();
        UpdateDerivedState();
        return RefreshAsync();
    }

    private void UpdateDerivedState()
    {
        var q = BuildQuery();
        var d = _scopeDefaults;
        var count = 0;
        count += q.Kind != d.Kind ? 1 : 0;
        count += q.Storage != d.Storage ? 1 : 0;
        count += q.MinSizeBytes != d.MinSizeBytes || q.MaxSizeBytes != d.MaxSizeBytes ? 1 : 0;
        count += q.AddedWithinDays != d.AddedWithinDays || q.AddedFromUtc != d.AddedFromUtc || q.AddedBeforeUtc != d.AddedBeforeUtc ? 1 : 0;
        count += q.SourceId != d.SourceId ? 1 : 0;
        count += q.TagId != d.TagId ? 1 : 0;
        count += q.CollectionId != d.CollectionId || q.IncludeSubcollections != d.IncludeSubcollections ? 1 : 0;
        count += q.FavoritesOnly != d.FavoritesOnly ? 1 : 0;
        count += q.Where is { } where && !Equals(q.Where, d.Where) ? where.TermCount : 0;
        ActiveFilterCount = count;
        HasActiveFilters = count > 0;
        CanClearSearch = count > 0 || !string.IsNullOrWhiteSpace(SearchText);
        FilterButtonText = count > 0 ? _l.Format("Library_FiltersActive", count) : _l.GetString("Library_Filters");
    }

    // ================================================================== loading

    /// <summary>
    /// Reloads the list for the current scope, search and filters (Phase 8):
    /// <list type="bullet">
    /// <item>an earlier refresh still running is cancelled — its page and count statements are interrupted in SQLite, so
    ///   typing a search never queues obsolete queries behind each other;</item>
    /// <item>the first page is shown without waiting for the total: counting every match of a filter on a large catalog
    ///   costs more than reading one page, so the count arrives afterwards ("counting…" until then);</item>
    /// <item>the previous selection is restored for rows that are still in the first page.</item>
    /// </list>
    /// </summary>
    public async Task RefreshAsync()
    {
        var generation = ++_generation;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        var ct = cts.Token;

        var query = BuildQuery();
        var previousSelection = _selectedIds.Length > 0 ? _selectedIds : TakeRestoredSelection();
        _pendingSelection = [.. previousSelection];
        ClearSelection();
        var items = CreateCollection(query, ct);
        Items = items;
        TotalCount = 0;
        CountText = _l.GetString("Library_Counting");
        IsLoadingList = true;
        var searching = query.Text is not null || HasActiveFilters;
        var filtered = searching || _scope.Kind != LibraryScopeKind.Section || _scopeDefaults.FavoritesOnly;
        EmptyTitle = filtered ? _l.GetString("Library_NoMatchTitle") : _l.GetString("Library_EmptyTitle");
        EmptyText = filtered ? _l.GetString("Library_NoMatchText") : _l.GetString("Library_EmptyText");
        try
        {
            // Started together: SqliteExecutor runs each on its own pooled connection (WAL readers do not block).
            var countTask = _catalog.CountItemsAsync(query, ct);
            await items.LoadNextPageAsync();
            if (generation != _generation)
            {
                return; // a newer refresh superseded this one
            }

            IsEmpty = items.Count == 0 && !items.HasMoreItems;
            IsLoadingList = false;

            var count = await countTask;
            if (generation != _generation)
            {
                return;
            }

            TotalCount = (int)Math.Min(count, int.MaxValue);
            var countText = count.ToString("N0", CultureInfo.CurrentCulture);
            CountText = searching ? _l.Format("Library_MatchCount", countText) : _l.Format("Library_Count", countText);
            IsEmpty = count == 0;
            if (searching)
            {
                // Phase 18 (ADR-138): a screen reader hears the outcome of a search without leaving the search box.
                _announcer.Announce(count == 0 ? EmptyTitle : CountText, AnnouncementKind.Status, "search");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // superseded
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            if (generation == _generation)
            {
                ShowMessage(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
            }
        }
        finally
        {
            if (generation == _generation)
            {
                IsLoadingList = false;
            }
        }
    }

    /// <summary>Raised after a refresh with the rows of the previous selection that are still listed (the page selects them).</summary>
    public event EventHandler<IReadOnlyList<ItemRow>>? SelectionRestoreRequested;

    /// <summary>A page request or the first page of a refresh is running.</summary>
    [ObservableProperty]
    public partial bool IsLoadingList { get; set; }

    /// <summary>
    /// Re-selects rows of the previous selection as their pages arrive (Phase 11: not only the first page). Ids that are not
    /// listed any more (deleted, filtered out) are simply never matched: an action never targets a row the user cannot see.
    /// </summary>
    private void RestoreFromPage(IReadOnlyList<ItemRow> rows)
    {
        if (_pendingSelection.Count == 0 || SelectionRestoreRequested is null)
        {
            return;
        }

        var matches = rows.Where(r => _pendingSelection.Remove(r.Id)).ToList();
        if (matches.Count == 0)
        {
            return;
        }

        _restoring = true;
        try
        {
            SelectionRestoreRequested.Invoke(this, matches);
        }
        finally
        {
            _restoring = false;
        }
    }

    private HashSet<Guid> _pendingSelection = [];
    private bool _restoring;

    /// <summary>
    /// Phase 13.2: duration/dimension badges for one page, read from stored media analysis (one indexed lookup per
    /// <see cref="ArchiveX.Application.Media.MediaLimits.MaxBadgeItems"/> rows). A failure only costs the badges, never the page.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, ArchiveX.Application.Media.MediaBadge>> ReadBadgesAsync(IReadOnlyList<LibraryItem> items, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return new Dictionary<Guid, ArchiveX.Application.Media.MediaBadge>();
        }

        try
        {
            var result = new Dictionary<Guid, ArchiveX.Application.Media.MediaBadge>();
            foreach (var chunk in items.Select(i => i.Id).Chunk(ArchiveX.Application.Media.MediaLimits.MaxBadgeItems))
            {
                foreach (var (id, badge) in await _media.GetBadgesAsync(chunk, ct))
                {
                    result[id] = badge;
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Media badges could not be read for a page");
            return new Dictionary<Guid, ArchiveX.Application.Media.MediaBadge>();
        }
    }

    private IncrementalCollection<ItemRow> CreateCollection(ItemQuery query, CancellationToken cancellationToken = default)
    {
        var collection = _lists.Create<ItemRow>(async (cursor, ct) =>
        {
            var page = await _catalog.QueryItemsAsync(query with { Cursor = cursor }, ct);
            var badges = await ReadBadgesAsync(page.Items, ct);
            return (page.Items.Select(i => ItemRow.From(i, _l, badges.GetValueOrDefault(i.Id))).ToArray(), page.NextCursor);
        }, cancellationToken);
        collection.LoadFailed += (_, ex) => ShowMessage(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        collection.PageLoaded += (_, rows) => RestoreFromPage(rows);
        return collection;
    }

    // ================================================================== selection

    public async Task SetSelectionAsync(IReadOnlyList<ItemRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (!_restoring && rows.Count > 0)
        {
            _pendingSelection.Clear(); // the user chose a new selection: stop re-selecting the old one
        }

        _selectedIds = rows.Select(r => r.Id).ToArray();
        ClearDiscovery(); // Phase 12: explanations and similar files belong to the previous selection
        HasSelection = _selectedIds.Length > 0;
        HasMultiSelection = _selectedIds.Length > 1;
        HasSingleSelection = _selectedIds.Length == 1;
        IsPairSelected = _selectedIds.Length == 2;
        SelectionText = _l.Format("Library_SelectedCount", _selectedIds.Length.ToString("N0", CultureInfo.CurrentCulture));
        if (SelectedId is { } id)
        {
            await LoadDetailsAsync(id);
        }
    }

    private async Task LoadDetailsAsync(Guid id)
    {
        try
        {
            var item = await _catalog.GetItemAsync(id);
            if (item is null || SelectedId != id)
            {
                return;
            }

            var locations = await _catalog.GetLocationsAsync(item.Id);
            var tags = await _tags.GetTagsForItemAsync(item.Id);
            var collections = await _collections.GetCollectionsForItemAsync(item.Id);
            var vaultRoot = await _vault.GetRootAsync();

            // Phase 15: why an unreachable copy is unreachable comes from its folder's state (drive, share, other device, access).
            var sourceStates = new Dictionary<Guid, SourceState>();
            foreach (var sourceId in locations.Where(l => l.SourceId is not null && l.Availability != AvailabilityStatus.Available)
                         .Select(l => l.SourceId!.Value).Distinct())
            {
                if (await _sources.GetAsync(sourceId) is { } owner)
                {
                    sourceStates[sourceId] = owner.State;
                }
            }

            if (SelectedId != id)
            {
                return; // selection moved on while loading
            }

            SelectedName = Domain.Search.UntrustedText.ForDisplay(item.DisplayName);
            SelectedDescription = item.Description ?? string.Empty;
            SelectedHasDescription = !string.IsNullOrWhiteSpace(item.Description);
            SelectedIsFavorite = item.IsFavorite;
            SelectedSummary = string.Join(" · ",
                Labels.Storage(item.Storage, _l), Labels.Availability(item.Availability, _l),
                ByteSizeFormatter.Format(item.SizeBytes, CultureInfo.CurrentCulture));

            Locations.Clear();
            foreach (var location in locations)
            {
                Locations.Add(location.Kind == StorageKind.Managed
                    ? new LocationRow(_l.GetString("Location_Managed"), Path.Combine(vaultRoot, ManagedBlob.RelativePathFor(location.BlobHash).Replace('/', '\\')), Labels.Availability(location.Availability, _l))
                    : new LocationRow(_l.GetString("Location_Referenced"), location.Path ?? string.Empty,
                        Labels.LocationAvailability(location.Availability,
                            location.SourceId is { } owner && sourceStates.TryGetValue(owner, out var state) ? state : null, _l)));
            }

            Replace(SelectedTags, tags.Select(t => new TagChip(t.Id, t.Name, t.Color, _l.Format("A11y_RemoveTag", t.Name))));
            Replace(SelectedCollections, collections.Select(c => new CollectionChip(c.Id, c.Name, _l.Format("A11y_RemoveFromCollection", c.Name))));
            SelectedHasTags = SelectedTags.Count > 0;
            SelectedHasCollections = SelectedCollections.Count > 0;

            var referenced = locations.FirstOrDefault(l => l.Kind == StorageKind.Referenced && l.Availability == AvailabilityStatus.Available);
            SelectedReferencedPath = referenced?.Path;
            CanCopyToVault = !item.Storage.HasFlag(StoragePresence.Managed) && referenced is not null;
            SelectedExtension = item.Extension;
            await Details.LoadAsync(item, locations);
            _ = ExplainSelectedAsync(id);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            ShowMessage(NoticeSeverity.Error, _l.Format("Library_LoadFailed", ErrorText.Describe(ex, _l)));
        }
    }

    private void ClearSelection()
    {
        _selectedIds = [];
        SelectedReferencedPath = null;
        HasSelection = false;
        HasSingleSelection = false;
        HasMultiSelection = false;
        IsPairSelected = false;
        CanCopyToVault = false;
        Locations.Clear();
        SelectedTags.Clear();
        SelectedCollections.Clear();
        Details.Clear();
        ClearDiscovery();
    }

    /// <summary>Lowercase extension of the single selected item.</summary>
    public string SelectedExtension { get; private set; } = string.Empty;

    /// <summary>Loads a list row's thumbnail. Cancelled when the row is recycled (scrolled off screen).</summary>
    public async Task LoadRowThumbnailAsync(ItemRow row, int decodePixelWidth)
    {
        ArgumentNullException.ThrowIfNull(row);
        var ct = row.BeginThumbnail();
        try
        {
            var result = await Task.Run(() => _thumbnails.GetAsync(row.Id, ThumbnailSize.Small, ct), ct);
            if (result.Status != ThumbnailStatus.Ready || ct.IsCancellationRequested)
            {
                return;
            }

            var image = await _images.FromEncodedAsync(result.EncodedImage, decodePixelWidth);
            if (!ct.IsCancellationRequested)
            {
                row.Thumbnail = image;
                row.ThumbnailIsStale = result.Freshness == ThumbnailFreshness.CachedUnverified;
            }
        }
        catch (OperationCanceledException)
        {
            // the row left the screen
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException or DbException)
        {
            _logger.LogDebug(ex, "Row thumbnail failed for item {ItemId}", row.Id);
        }
    }

    /// <summary>Position of <paramref name="row"/> in the loaded list and the total count, for the preview indicator.</summary>
    public (int Position, int Count) PositionOf(ItemRow row) => (Items.IndexOf(row), Math.Max(TotalCount, Items.Count));

    /// <summary>Items matching the current view (the list loads them page by page).</summary>
    public int TotalCount { get; private set; }

    // ================================================================== organization actions

    /// <summary>Single selection: toggles. Multi-selection: sets every selected item to <paramref name="favorite"/>.</summary>
    public Task ToggleFavoriteAsync() => SetFavoriteAsync(!SelectedIsFavorite);

    public async Task SetFavoriteAsync(bool favorite)
    {
        var ids = _selectedIds;
        if (ids.Length == 0)
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _catalog.SetFavoriteAsync(ids, favorite);
            if (ids.Length == 1)
            {
                SelectedIsFavorite = favorite;
            }

            foreach (var row in Items.Where(r => ids.Contains(r.Id)))
            {
                row.IsFavorite = favorite;
            }
            ShowMessage(NoticeSeverity.Success, favorite ? _l.Format("Library_FavoriteAdded", ids.Length) : _l.Format("Library_FavoriteRemoved", ids.Length));
        });

        if (FavoritesOnly && !favorite)
        {
            await RefreshAsync(); // the item no longer matches
        }
    }

    public async Task AssignTagAsync(Guid tagId)
    {
        var ids = _selectedIds;
        if (ids.Length == 0)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var added = await _tags.AssignAsync(tagId, ids);
            var name = AllTags.FirstOrDefault(t => t.Id == tagId)?.Name ?? string.Empty;
            ShowMessage(NoticeSeverity.Success, _l.Format("Library_TagAssigned", name, added));
            await AfterOrganizationChangeAsync(ids);
        });
    }

    public async Task CreateAndAssignTagAsync(string name, string? color)
    {
        await RunAsync(async () =>
        {
            var tag = await _tags.CreateAsync(name, color);
            await ReloadOptionsAsync();
            if (_selectedIds.Length > 0)
            {
                await AssignTagAsync(tag.Id);
            }
        });
    }

    public async Task RemoveTagAsync(Guid tagId)
    {
        var ids = _selectedIds;
        await RunAsync(async () =>
        {
            await _tags.UnassignAsync(tagId, ids);
            await AfterOrganizationChangeAsync(ids);
        });
    }

    public async Task AddToCollectionAsync(Guid collectionId)
    {
        var ids = _selectedIds;
        if (ids.Length == 0)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var added = await _collections.AddItemsAsync(collectionId, ids);
            var name = ManualCollections.FirstOrDefault(c => c.Id == collectionId)?.Label.Trim() ?? string.Empty;
            ShowMessage(NoticeSeverity.Success, _l.Format("Library_AddedToCollection", added, name, ids.Length - added));
            await AfterOrganizationChangeAsync(ids);
        });
    }

    public async Task CreateCollectionAndAddAsync(string name)
    {
        await RunAsync(async () =>
        {
            var collection = await _collections.CreateAsync(name);
            await ReloadOptionsAsync();
            if (_selectedIds.Length > 0)
            {
                await AddToCollectionAsync(collection.Id);
            }
        });
    }

    public async Task RemoveFromCollectionAsync(Guid collectionId)
    {
        var ids = _selectedIds;
        await RunAsync(async () =>
        {
            var removed = await _collections.RemoveItemsAsync(collectionId, ids);
            ShowMessage(NoticeSeverity.Success, _l.Format("Library_RemovedFromCollection", removed));
            await AfterOrganizationChangeAsync(ids);
        });
    }

    /// <summary>In a manual collection view: removes the selected items from that collection (files untouched).</summary>
    public Task RemoveSelectionFromScopeAsync() =>
        _scope is { Kind: LibraryScopeKind.Collection, Id: { } id } ? RemoveFromCollectionAsync(id) : Task.CompletedTask;

    public async Task SaveAsSmartCollectionAsync(string name)
    {
        await RunAsync(async () =>
        {
            var created = await _collections.CreateSmartAsync(name, BuildQuery());
            ShowMessage(NoticeSeverity.Success, _l.Format("Library_SmartSaved", created.Name));
        });
    }

    public async Task UpdateSmartCollectionAsync()
    {
        if (_scope is not { Kind: LibraryScopeKind.Collection, Id: { } id } || !IsSmartScope)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var query = BuildQuery();
            await _collections.UpdateSmartFilterAsync(id, query);
            _scopeDefaults = query with { Cursor = null };
            UpdateDerivedState();
            ShowMessage(NoticeSeverity.Success, _l.Format("Library_SmartUpdated", Title));
        });
    }

    /// <summary>
    /// After a tag or collection change: if the change can affect which items match (the list is filtered by
    /// a tag or collection, or searched), reload the list; otherwise refresh only the details pane.
    /// </summary>
    private async Task AfterOrganizationChangeAsync(Guid[] ids)
    {
        var query = BuildQuery();
        if (query.TagId is not null || query.CollectionId is not null || query.Text is not null)
        {
            await RefreshAsync();
            return;
        }

        if (ids.Length == 1 && SelectedId == ids[0])
        {
            await LoadDetailsAsync(ids[0]);
        }
    }

    // ================================================================== import

    public Task CopySelectedToVaultAsync() =>
        SelectedId is { } id && SelectedReferencedPath is { } path ? ImportAsync([path], id) : Task.CompletedTask;

    public async Task ImportAsync(IReadOnlyList<string> paths, Guid? attachTo = null)
    {
        if (IsImporting || paths.Count == 0)
        {
            return;
        }

        // The import runs as a durable background job: it continues if this page is left, survives a restart (the user
        // resumes it from Recovery), and appears in Background Tasks. This view model only observes it.
        IsImporting = true;
        HasMessage = false;
        ImportProgress = 0;
        ImportStatus = _l.Format("Library_Importing", 1, paths.Count, Path.GetFileName(paths[0]));
        var dispatcher = _dispatcher;
        void OnChanged(object? sender, JobChangedEventArgs e)
        {
            if (e.Job.Id == _importJobId && e.LiveProgress is { } p)
            {
                dispatcher.TryEnqueue(() =>
                {
                    ImportProgress = p.BytesTotal is > 0 ? p.BytesDone * 100.0 / p.BytesTotal.Value : 0;
                    ImportStatus = _l.Format("Library_Importing", Math.Min(p.ItemsDone + 1, paths.Count), paths.Count, p.Detail ?? string.Empty);
                });
            }
        }

        _scheduler.JobChanged += OnChanged;
        try
        {
            var files = paths.Select(p => new ImportBatchFile(p) { AttachToItemId = attachTo }).ToArray();
            var subject = paths.Count == 1 ? Path.GetFileName(paths[0]) : _l.Format("Jobs_FilesSubject", paths.Count);
            var job = (await _scheduler.EnqueueAsync(JobRequests.Import(files, subject))).Job;
            _importJobId = job.Id;
            var final = await _scheduler.WaitForSettledAsync(job.Id);
            var failures = (await _jobStore.GetErrorsAsync(job.Id, 20))
                .Where(e => e.Severity == JobErrorSeverity.Item)
                .Select(e => $"{Path.GetFileName(e.Target ?? string.Empty)}: {ImportErrorText(e)}")
                .ToList();
            if (final.State == JobState.Completed && final.ResultJson is { } json)
            {
                var r = JobJson.Deserialize<ArchiveX.Storage.Import.ImportBatchResult>(json, "result");
                var summary = _l.Format("Library_ImportSummary", r.Imported, r.Deduplicated, r.Failed);
                if (failures.Count > 0)
                {
                    summary += Environment.NewLine + string.Join(Environment.NewLine, failures.Take(5));
                }

                ShowMessage(r.Failed == 0 ? NoticeSeverity.Success : r.Imported > 0 ? NoticeSeverity.Warning : NoticeSeverity.Error, summary);
            }
            else
            {
                var key = final.State switch
                {
                    JobState.Cancelled => "Library_ImportJobCancelled",
                    JobState.Failed => "Library_ImportJobFailed",
                    _ => "Library_ImportJobStopped",
                };
                ShowMessage(final.State == JobState.Failed ? NoticeSeverity.Error : NoticeSeverity.Warning,
                    _l.Format(key, final.Error ?? string.Empty, ReliabilityText.State(final.State, _l)));
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or JobFailedException or IOException)
        {
            _logger.LogWarning(ex, "Import job could not be queued or observed");
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            _scheduler.JobChanged -= OnChanged;
            IsImporting = false;
            _importJobId = null;
        }

        await RefreshAsync();
    }

    public void CancelImport()
    {
        if (_importJobId is { } id)
        {
            _ = _scheduler.CancelAsync(id);
        }
    }

    private string ImportErrorText(JobErrorRecord error) =>
        error.Code.StartsWith("import.", StringComparison.Ordinal) && Enum.TryParse<ImportFailure>(error.Code["import.".Length..], out var reason)
            ? _l.GetString("ImportFailure_" + reason)
            : error.Message;

    public void ReportError(string message) => ShowMessage(NoticeSeverity.Error, message);

    // ================================================================== helpers

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            _logger.LogWarning(ex, "Library organization action failed");
            ShowMessage(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private static bool IsExpected(Exception ex) =>
        ex is DbException or InvalidOperationException or CatalogException or ArgumentException or FormatException or IOException;

    /// <summary>Phase 19: the selected items, for file operations planned from the page.</summary>
    public IReadOnlyList<Guid> SelectedItemIds => _selectedIds;

    /// <summary>Phase 19: shows the result of planning or starting a file operation in the page's message bar.</summary>
    /// <summary>Phase 20: power tools (bulk rename) are offered only when advanced features are on (ADR-154).</summary>
    public bool ShowPowerTools => _settings.Current.AdvancedFeaturesEnabled;

    public void ReportFileOperation(bool success, string message) => ShowMessage(success ? NoticeSeverity.Success : NoticeSeverity.Error, message);

    private void ShowMessage(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }

    private static DateTimeOffset LocalMidnight(DateTime date)
    {
        var local = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();
    }

    private static FileKind KindFromIndex(int index) => index switch
    {
        1 => FileKind.Image,
        2 => FileKind.Video,
        3 => FileKind.Audio,
        4 => FileKind.Document,
        5 => FileKind.Archive,
        _ => FileKind.Other,
    };

    private static int IndexFromKind(FileKind kind) => kind switch
    {
        FileKind.Image => 1,
        FileKind.Video => 2,
        FileKind.Audio => 3,
        FileKind.Document => 4,
        FileKind.Archive => 5,
        _ => 6,
    };

    private static int IndexOfSort(ItemSortField sort) => sort switch
    {
        ItemSortField.Relevance => SortRelevance,
        ItemSortField.Added => SortAdded,
        ItemSortField.Size => SortSize,
        _ => SortName,
    };

    private string SizeLabel(long? min, long? max)
    {
        var culture = CultureInfo.CurrentCulture;
        return (min, max) switch
        {
            (null, { } b) => "< " + ByteSizeFormatter.Format(b, culture),
            ({ } a, null) => "≥ " + ByteSizeFormatter.Format(a, culture),
            ({ } a, { } b) => ByteSizeFormatter.Format(a, culture) + " – " + ByteSizeFormatter.Format(b, culture),
            _ => _l.GetString("Filter_SizeAny"),
        };
    }

    /// <summary>Selects the option with <paramref name="id"/>; a filter that refers to something deleted gets a visible placeholder.</summary>
    private FilterOption Pick(ObservableCollection<FilterOption> options, Guid? id) =>
        options.FirstOrDefault(o => o.Id == id)
        ?? AddOption(options, new FilterOption(id, _l.GetString("Filter_Deleted")));

    private static T AddOption<T>(ObservableCollection<T> options, T option)
    {
        options.Add(option);
        return option;
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }
}
