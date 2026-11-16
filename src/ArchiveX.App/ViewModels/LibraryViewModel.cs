using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;

namespace ArchiveX.App.ViewModels;

/// <summary>All Files / Managed Archive: paged item list, details with physical locations, and managed import.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The CancellationTokenSource is created and disposed within each operation (finally block). Making transient view models IDisposable would make the DI root container retain them.")]
public sealed partial class LibraryViewModel : ObservableObject
{
    private const int PageSize = 200;

    private readonly ILibraryCatalog _catalog;
    private readonly IManagedImporter _importer;
    private readonly IManagedStorageLocation _vault;
    private readonly ILocalizer _l;
    private readonly ILogger<LibraryViewModel> _logger;
    private CancellationTokenSource? _importCts;
    private bool _initialized;

    public LibraryViewModel(ILibraryCatalog catalog, IManagedImporter importer, IManagedStorageLocation vault, ILocalizer localizer, ILogger<LibraryViewModel> logger)
    {
        _catalog = catalog;
        _importer = importer;
        _vault = vault;
        _l = localizer;
        _logger = logger;
        Items = CreateCollection();
    }

    [ObservableProperty]
    public partial IncrementalCollection<ItemRow> Items { get; set; }

    [ObservableProperty]
    public partial int FilterIndex { get; set; }

    [ObservableProperty]
    public partial string CountText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasSelection { get; set; }

    [ObservableProperty]
    public partial string SelectedName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedDescription { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanCopyToVault { get; set; }

    public ObservableCollection<LocationRow> Locations { get; } = [];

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
    public partial InfoBarSeverity MessageSeverity { get; set; }

    private Guid? SelectedId { get; set; }

    private string? SelectedReferencedPath { get; set; }

    public async Task InitializeAsync(StoragePresence filter)
    {
        _initialized = false;
        FilterIndex = filter switch
        {
            StoragePresence.Managed => 1,
            StoragePresence.Referenced => 2,
            _ => 0,
        };
        _initialized = true;
        await RefreshAsync();
    }

    partial void OnFilterIndexChanged(int value)
    {
        if (_initialized)
        {
            _ = RefreshAsync();
        }
    }

    public async Task RefreshAsync()
    {
        ClearSelection();
        Items = CreateCollection();
        try
        {
            var count = await _catalog.CountItemsAsync(BaseQuery());
            CountText = _l.Format("Library_Count", count.ToString("N0", CultureInfo.CurrentCulture));
            IsEmpty = count == 0;
            await Items.LoadNextPageAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            ShowMessage(InfoBarSeverity.Error, _l.Format("Library_LoadFailed", ex.Message));
        }
    }

    public async Task SelectAsync(ItemRow? row)
    {
        if (row is null)
        {
            ClearSelection();
            return;
        }

        try
        {
            var item = await _catalog.GetItemAsync(row.Id);
            if (item is null)
            {
                ClearSelection();
                return;
            }

            var locations = await _catalog.GetLocationsAsync(item.Id);
            var vaultRoot = await _vault.GetRootAsync();
            SelectedId = item.Id;
            SelectedName = item.DisplayName;
            SelectedDescription = item.Description ?? string.Empty;
            SelectedSummary = string.Join(" · ",
                Labels.Storage(item.Storage, _l), Labels.Availability(item.Availability, _l),
                ByteSizeFormatter.Format(item.SizeBytes, CultureInfo.CurrentCulture));

            Locations.Clear();
            foreach (var location in locations)
            {
                Locations.Add(location.Kind == StorageKind.Managed
                    ? new LocationRow(_l.GetString("Location_Managed"), Path.Combine(vaultRoot, ManagedBlob.RelativePathFor(location.BlobHash).Replace('/', '\\')), Labels.Availability(location.Availability, _l))
                    : new LocationRow(_l.GetString("Location_Referenced"), location.Path ?? string.Empty, Labels.Availability(location.Availability, _l)));
            }

            var referenced = locations.FirstOrDefault(l => l.Kind == StorageKind.Referenced && l.Availability == AvailabilityStatus.Available);
            SelectedReferencedPath = referenced?.Path;
            CanCopyToVault = !item.Storage.HasFlag(StoragePresence.Managed) && referenced is not null;
            HasSelection = true;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            ShowMessage(InfoBarSeverity.Error, _l.Format("Library_LoadFailed", ex.Message));
        }
    }

    public Task CopySelectedToVaultAsync() =>
        SelectedId is { } id && SelectedReferencedPath is { } path ? ImportAsync([path], id) : Task.CompletedTask;

    public async Task ImportAsync(IReadOnlyList<string> paths, Guid? attachTo = null)
    {
        if (IsImporting || paths.Count == 0)
        {
            return;
        }

        _importCts = new CancellationTokenSource();
        IsImporting = true;
        HasMessage = false;
        var imported = 0;
        var deduplicated = 0;
        var failures = new List<string>();
        try
        {
            for (var i = 0; i < paths.Count; i++)
            {
                var name = Path.GetFileName(paths[i]);
                ImportStatus = _l.Format("Library_Importing", i + 1, paths.Count, name);
                ImportProgress = 0;
                var progress = new Progress<ImportProgress>(p =>
                {
                    ImportProgress = p.TotalBytes == 0 ? 100 : p.BytesProcessed * 100.0 / p.TotalBytes;
                    ImportStatus = _l.Format("Library_Importing", i + 1, paths.Count, name) + " · " + _l.GetString("ImportStage_" + p.Stage);
                });

                try
                {
                    var result = await _importer.ImportAsync(new ImportRequest(paths[i]) { AttachToItemId = attachTo }, progress, _importCts.Token);
                    imported++;
                    if (result.Deduplicated)
                    {
                        deduplicated++;
                    }
                }
                catch (ImportException ex)
                {
                    _logger.LogWarning(ex, "Import of {Path} failed", paths[i]);
                    failures.Add($"{name}: {Labels.ImportFailure(ex, _l)}");
                }
                catch (OperationCanceledException)
                {
                    failures.Add($"{name}: {_l.GetString("Library_ImportCancelled")}");
                    break;
                }
            }
        }
        finally
        {
            IsImporting = false;
            _importCts.Dispose();
            _importCts = null;
        }

        var summary = _l.Format("Library_ImportSummary", imported, deduplicated, failures.Count);
        if (failures.Count > 0)
        {
            summary += Environment.NewLine + string.Join(Environment.NewLine, failures.Take(5));
        }

        ShowMessage(failures.Count == 0 ? InfoBarSeverity.Success : imported > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Error, summary);
        await RefreshAsync();
    }

    public void CancelImport() => _importCts?.Cancel();

    public void ReportError(string message) => ShowMessage(InfoBarSeverity.Error, message);

    private ItemQuery BaseQuery() => new()
    {
        Storage = FilterIndex switch
        {
            1 => StoragePresence.Managed,
            2 => StoragePresence.Referenced,
            _ => StoragePresence.None,
        },
        PageSize = PageSize,
    };

    private IncrementalCollection<ItemRow> CreateCollection()
    {
        var collection = new IncrementalCollection<ItemRow>(async cursor =>
        {
            var page = await _catalog.QueryItemsAsync(BaseQuery() with { Cursor = cursor });
            return (page.Items.Select(i => ItemRow.From(i, _l)).ToArray(), page.NextCursor);
        });
        collection.LoadFailed += (_, ex) => ShowMessage(InfoBarSeverity.Error, _l.Format("Library_LoadFailed", ex.Message));
        return collection;
    }

    private void ClearSelection()
    {
        SelectedId = null;
        SelectedReferencedPath = null;
        HasSelection = false;
        CanCopyToVault = false;
        Locations.Clear();
    }

    private void ShowMessage(InfoBarSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
    }
}
