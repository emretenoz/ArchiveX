using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ArchiveX.App.ViewModels;

/// <summary>One item in ArchiveX Trash. Every text is display-safe (file names are untrusted).</summary>
public sealed record TrashRow(Guid Id, string Name, string Path, string Reason, string Details, string AccessibleName)
{
    /// <summary>RA-01: the removed folder this item came from, when that is why it is in Trash.</summary>
    public Guid? RemovedFolderId { get; init; }

    /// <summary>The removed folder's path as it was registered (display-safe).</summary>
    public string? RemovedFolder { get; init; }
}

/// <summary>
/// Check #2 (CHECK2-001): ArchiveX Trash. Lists catalog items that are hidden from the library, says why each one is there, and restores
/// the chosen ones. Restoring changes the catalog only; it never moves, restores or deletes a file on disk. Check #2 final re-audit
/// (RA-01): items of a removed folder bring that folder back with them, and "Locate folder…" brings it back at a new place.
/// </summary>
public sealed partial class TrashViewModel : ObservableObject
{
    private const int PageSize = 200;

    private readonly ILibraryCatalog _catalog;
    private readonly SourceStorageService _storage;
    private readonly ILocalizer _l;
    private int _loaded;

    public TrashViewModel(ILibraryCatalog catalog, SourceStorageService storage, ILocalizer localizer)
    {
        _catalog = catalog;
        _storage = storage;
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

    /// <summary>RA-01: the selection names exactly one removed folder, so "Locate folder…" can bring it back at a new place.</summary>
    [ObservableProperty]
    public partial bool HasLocatableSelection { get; set; }

    [ObservableProperty]
    public partial bool CanLocate { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnSelectedCountChanged(int value) => CanRestore = value > 0 && !IsBusy;

    partial void OnHasLocatableSelectionChanged(bool value) => CanLocate = value && !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        CanRestore = SelectedCount > 0 && !value;
        CanLocate = HasLocatableSelection && !value;
    }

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

    /// <summary>
    /// Restores <paramref name="ids"/> and reports exactly what happened (and what did not). RA-01: items of a removed folder bring
    /// that folder back with them, whatever happened to it; the report says where the folder is and what is left to do.
    /// </summary>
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
            var report = await _storage.RestoreFromTrashAsync(ids);
            var parts = new List<string>();
            if (report.Restored > 0)
            {
                parts.Add(_l.Format("Trash_Restored", report.Restored));
            }

            if (report.FilesInRecycleBin > 0)
            {
                parts.Add(_l.Format("Trash_StillInRecycleBin", report.FilesInRecycleBin));
            }

            if (report.ExcludedItems > 0)
            {
                parts.Add(_l.Format("Trash_ExcludedStay", report.ExcludedItems));
            }

            foreach (var folder in report.Folders)
            {
                parts.Add(FolderText(folder));
            }

            foreach (var reason in report.Refused)
            {
                parts.Add(DomainText.Localize(reason, _l));
            }

            if (parts.Count == 0)
            {
                parts.Add(_l.GetString("Trash_NothingRestored"));
            }

            var warn = report.Restored == 0 || report.Refused.Count > 0 || report.Folders.Any(f => f.NeedsLocating);
            Show(warn ? NoticeSeverity.Warning : NoticeSeverity.Success, string.Join(" ", parts));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or ArgumentException or IOException or CatalogException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>RA-01: the removed folder of the selection, when the selected rows of removed folders all name the same one.</summary>
    public static (Guid Id, string Folder)? LocatableFolder(IEnumerable<TrashRow> selected)
    {
        ArgumentNullException.ThrowIfNull(selected);
        var folders = selected.Where(r => r.RemovedFolderId is not null)
            .Select(r => (Id: r.RemovedFolderId!.Value, Folder: r.RemovedFolder ?? string.Empty))
            .Distinct()
            .ToList();
        return folders.Count == 1 ? folders[0] : null;
    }

    /// <summary>RA-01: what bringing the removed folder back at <paramref name="newRoot"/> means (nothing changes yet).</summary>
    public async Task<RelocationCheck?> PrepareLocateAsync(Guid folderId, string newRoot)
    {
        try
        {
            IsBusy = true;
            var check = await _storage.CheckRelocationAsync(folderId, newRoot);
            if (!check.Probe.IsReachable)
            {
                Show(NoticeSeverity.Error, _l.Format("Sources_RelocateUnreachable", UntrustedText.ForDisplay(newRoot, 400)));
                return null;
            }

            return check;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException or ArgumentException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Text explaining why a folder could not be verified (for the confirmation dialog).</summary>
    public string MatchReason(IdentityMatch match) => _l.GetString("Sources_Match_" + match);

    /// <summary>Safety re-audit SR-01: names a missing folder id, which <see cref="IdentityMatch"/> alone reports as verified.</summary>
    public string MatchReason(RelocationCheck check) =>
        check.FolderIdMissing ? _l.GetString("Sources_Match_NoFolderId") : MatchReason(check.Match);

    /// <summary>RA-01: brings the removed folder back at <paramref name="newRoot"/> with its items (ids, tags, collections kept).</summary>
    public async Task LocateAsync(Guid folderId, string newRoot, bool confirmed)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var report = await _storage.ReattachRemovedFolderAsync(folderId, newRoot, confirmed);
            Show(NoticeSeverity.Success, _l.Format("Trash_FolderLocated", UntrustedText.ForDisplay(newRoot, 400), report.Restored));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or CatalogException or ArgumentException)
        {
            Show(NoticeSeverity.Error, _l.Format("Sources_RelocateFailed", ErrorText.Describe(ex, _l)));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string FolderText(RestoredFolder folder)
    {
        var path = UntrustedText.ForDisplay(folder.RootPath, 400);
        if (folder.RelocatedTo is { } moved)
        {
            return _l.Format("Trash_FolderBackFoundElsewhere", path, folder.ItemsBack, UntrustedText.ForDisplay(moved, 400));
        }

        return folder.State switch
        {
            SourceState.Available => _l.Format("Trash_FolderBack", path, folder.ItemsBack),
            SourceState.Offline or SourceState.Unreachable => _l.Format("Trash_FolderBackOffline", path, folder.ItemsBack),
            _ => _l.Format("Trash_FolderBackLocate", path, folder.ItemsBack),
        };
    }

    private TrashRow ToRow(TrashEntry entry)
    {
        var name = UntrustedText.ForDisplay(entry.DisplayName);
        var path = entry.Path is { } p ? UntrustedText.ForDisplay(p, 400) : _l.GetString("Trash_NoPath");
        var reason = entry.Reason switch
        {
            TrashReason.FolderRemoved => _l.Format("Trash_ReasonFolderRemoved", UntrustedText.ForDisplay(entry.RemovedFolder, 400)),
            TrashReason.FileRecycled => _l.GetString("Trash_ReasonRecycled"),
            TrashReason.Excluded => _l.GetString("Trash_ReasonExcluded"),
            _ => _l.GetString("Trash_ReasonOther"),
        };
        var details = _l.Format("Trash_Details", ReliabilityText.Time(entry.TrashedUtc, CultureInfo.CurrentCulture),
            Labels.Availability(entry.Availability, _l), entry.TagCount, entry.CollectionCount);
        return new TrashRow(entry.ItemId, name, path, reason, details, string.Join(", ", name, path, reason, details))
        {
            RemovedFolderId = entry.RemovedFolderId,
            RemovedFolder = entry.RemovedFolder is { } f ? UntrustedText.ForDisplay(f, 400) : null,
        };
    }

    public void ReportError(string text) => Show(NoticeSeverity.Error, text);

    private void Show(NoticeSeverity severity, string text)
    {
        MessageSeverity = severity;
        Message = text;
        HasMessage = true;
    }
}
