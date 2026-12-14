using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Catalog;

/// <summary>Why an item is in ArchiveX Trash (derived from its locations; Check #2, CHECK2-001).</summary>
public enum TrashReason
{
    /// <summary>Not determinable from the catalog (for example a deletion received from a synced device).</summary>
    Other = 0,

    /// <summary>Its referenced folder was removed from ArchiveX with its items. Adding the folder again brings the item back.</summary>
    FolderRemoved = 1,

    /// <summary>Its last copy was sent to the Windows Recycle Bin (duplicate clean-up or a file operation).</summary>
    FileRecycled = 2,

    /// <summary>ADR-171: every copy is in a folder excluded from the library. Removing the exclusion brings the item back.</summary>
    Excluded = 3,
}

/// <summary>One item in ArchiveX Trash, with what the user needs to recognise it. Text fields are untrusted (file names).</summary>
public sealed record TrashEntry(
    Guid ItemId,
    string DisplayName,
    DateTimeOffset TrashedUtc,
    TrashReason Reason,
    string? Path,
    AvailabilityStatus Availability,
    string? RemovedFolder,
    int TagCount,
    int CollectionCount)
{
    /// <summary>RA-01: the id of <see cref="RemovedFolder"/> (to restore or locate that folder from Trash).</summary>
    public Guid? RemovedFolderId { get; init; }
}

/// <summary>
/// The result of restoring items from ArchiveX Trash. Restoring changes the catalog only, never files on disk.
/// </summary>
/// <param name="Restored">Items that are back in the library.</param>
/// <param name="FoldersToAddAgain">
/// Removed folders whose items were not restored: their only copies are in a folder that is no longer registered, so the user adds the
/// folder again (which brings its items back with it).
/// </param>
/// <param name="FilesInRecycleBin">Restored items whose file is still in the Windows Recycle Bin (restore it there, then rescan).</param>
public sealed record TrashRestoreResult(int Restored, IReadOnlyList<string> FoldersToAddAgain, int FilesInRecycleBin)
{
    /// <summary>
    /// RA-01: the source ids of <see cref="FoldersToAddAgain"/>. The catalog alone never brings a removed folder back;
    /// <c>SourceStorageService.RestoreFromTrashAsync</c> does, because it must also check what is at the folder's path now.
    /// </summary>
    public IReadOnlyList<Guid> RemovedFolderIds { get; init; } = [];

    /// <summary>ADR-171: items not restored because their folders are excluded; the exclusion is removed instead.</summary>
    public int ExcludedItems { get; init; }
}
