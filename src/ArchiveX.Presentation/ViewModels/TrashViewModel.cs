using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>One item in ArchiveX Trash. Every text is display-safe (file names are untrusted).</summary>
public sealed record TrashRow(Guid Id, string Name, string Path, string Reason, string Details, string AccessibleName);

/// <summary>
/// Check #2 (CHECK2-001): ArchiveX Trash. Lists catalog items that are hidden from the library, says why each one is there, and restores
/// the chosen ones. Restoring changes the catalog only; it never moves, restores or deletes a file on disk.
/// </summary>
public sealed partial class TrashViewModel : ObservableObject
{
    private const int PageSize = 200;

    private readonly ILibraryCatalog _catalog;
    private readonly ILocalizer _l;
    private int _loaded;

    public TrashViewModel(ILibraryCatalog catalog, ILocalizer localizer)
    {
        _catalog = catalog;
        _l = localizer;
    }

    public ObservableCollection<TrashRow> Entries { get; } = [];

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial int SelectedCount { get; set; }

    [ObservableProperty]
    public partial bool CanRestore { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnSelectedCountChanged(int value) => CanRestore = value > 0 && !IsBusy;

    partial void OnIsBusyChanged(bool value) => CanRestore = SelectedCount > 0 && !value;

    public async Task LoadAsync()
    {
        _loaded = 0;
        Entries.Clear();
        await LoadMoreAsync();
    }

    public async Task LoadMoreAsync()
    {
        try
        {
            var page = await _catalog.ListTrashAsync(_loaded, PageSize);
            foreach (var entry in page)
            {
                Entries.Add(ToRow(entry));
            }

            _loaded += page.Count;
            HasMore = page.Count == PageSize;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }

        IsEmpty = Entries.Count == 0;
    }

    /// <summary>Restores <paramref name="ids"/> and reports exactly what happened (and what did not).</summary>
    public async Task RestoreAsync(IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0 || IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _catalog.RestoreFromTrashAsync(ids);
            var parts = new List<string>();
            if (result.Restored > 0)
            {
                parts.Add(_l.Format("Trash_Restored", result.Restored));
            }

            if (result.FilesInRecycleBin > 0)
            {
                parts.Add(_l.Format("Trash_StillInRecycleBin", result.FilesInRecycleBin));
            }

            foreach (var folder in result.FoldersToAddAgain)
            {
                parts.Add(_l.Format("Trash_AddFolderAgain", UntrustedText.ForDisplay(folder, 400)));
            }

            if (parts.Count == 0)
            {
                parts.Add(_l.GetString("Trash_NothingRestored"));
            }

            Show(result.FoldersToAddAgain.Count > 0 || result.Restored == 0 ? NoticeSeverity.Warning : NoticeSeverity.Success, string.Join(" ", parts));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or IOException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private TrashRow ToRow(TrashEntry entry)
    {
        var name = UntrustedText.ForDisplay(entry.DisplayName);
        var path = entry.Path is { } p ? UntrustedText.ForDisplay(p, 400) : _l.GetString("Trash_NoPath");
        var reason = entry.Reason switch
        {
            TrashReason.FolderRemoved => _l.Format("Trash_ReasonFolderRemoved", UntrustedText.ForDisplay(entry.RemovedFolder, 400)),
            TrashReason.FileRecycled => _l.GetString("Trash_ReasonRecycled"),
            _ => _l.GetString("Trash_ReasonOther"),
        };
        var details = _l.Format("Trash_Details", ReliabilityText.Time(entry.TrashedUtc, CultureInfo.CurrentCulture),
            Labels.Availability(entry.Availability, _l), entry.TagCount, entry.CollectionCount);
        return new TrashRow(entry.ItemId, name, path, reason, details, string.Join(", ", name, path, reason, details));
    }

    private void Show(NoticeSeverity severity, string text)
    {
        MessageSeverity = severity;
        Message = text;
        HasMessage = true;
    }
}
