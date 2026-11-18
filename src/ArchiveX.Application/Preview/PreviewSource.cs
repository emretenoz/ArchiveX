using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Preview;

/// <summary>Outcome of looking for a readable copy of an item.</summary>
public enum SourceStatus
{
    /// <summary>A copy exists and its basic properties could be read just now.</summary>
    Available = 0,

    /// <summary>The item does not exist (or is in the trash and was purged).</summary>
    ItemNotFound,

    /// <summary>The item has no physical location at all.</summary>
    NoLocation,

    /// <summary>The drive or share holding the only copies is not connected.</summary>
    Offline,

    /// <summary>The file is no longer at the recorded path.</summary>
    Missing,

    /// <summary>The file exists but cannot be read (permissions, locks, I/O errors).</summary>
    Inaccessible,

    /// <summary>
    /// The file is a cloud placeholder whose bytes are not on this PC. Reading it would download it, so
    /// ArchiveX only does that after the user asks.
    /// </summary>
    OnlineOnly,

    /// <summary>The path is a symbolic link or junction. Links are never followed.</summary>
    Link,
}

/// <summary>
/// One readable copy of an item, chosen by <see cref="IPreviewSourceResolver"/>, with the facts read from the
/// file system just now (<see cref="CheckedUtc"/>) next to the facts the catalog recorded earlier.
/// </summary>
public sealed record PreviewSource
{
    public required Guid ItemId { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Lowercase extension of the item name (without the dot).</summary>
    public required string Extension { get; init; }

    /// <summary>Physical file that is read. For managed copies this is the read-only blob in the vault.</summary>
    public required string Path { get; init; }

    public required Guid LocationId { get; init; }

    public required StorageKind Kind { get; init; }

    /// <summary>Size read from the file system when the source was resolved.</summary>
    public required long Length { get; init; }

    public required DateTimeOffset LastWriteUtc { get; init; }

    public DateTimeOffset? CreationUtc { get; init; }

    public required DateTimeOffset CheckedUtc { get; init; }

    /// <summary>Content hash recorded in the catalog (always known for managed copies).</summary>
    public ContentHash ContentHash { get; init; }

    /// <summary>
    /// Referenced only: the file's size or modification time differs from what the last scan recorded.
    /// Previews always show the current bytes; the catalog catches up at the next rescan.
    /// </summary>
    public bool ChangedSinceScan { get; init; }

    /// <summary>
    /// Stable identity of these exact bytes, used as the thumbnail cache identity. Managed: the blob hash
    /// (immutable). Referenced: path key + size + last write time, so any change produces a new identity.
    /// </summary>
    public required string ContentIdentity { get; init; }

    /// <summary>
    /// Phase 13.1, decoder worker only: an already open, read-only handle to the file (duplicated into the worker by ArchiveX).
    /// When set, decoders read through it and never open <see cref="Path"/>; the handle is owned by whoever created the source.
    /// </summary>
    public Microsoft.Win32.SafeHandles.SafeFileHandle? FileHandle { get; init; }
}

/// <summary>Result of resolving an item to a readable copy.</summary>
public sealed record SourceResolution(SourceStatus Status, PreviewSource? Source)
{
    /// <summary>
    /// When the item cannot be read now: the identity of the bytes the catalog last recorded, so a thumbnail
    /// cached earlier can still be shown (clearly marked as not verified).
    /// </summary>
    public string? LastKnownIdentity { get; init; }

    public LibraryItemSnapshot? Item { get; init; }
}

/// <summary>The catalog facts about an item that previews and the details pane need.</summary>
public sealed record LibraryItemSnapshot(LibraryItem Item, IReadOnlyList<FileLocation> Locations);

/// <summary>
/// Picks the copy of an item to read for previews. Managed copies win (verified, immutable); referenced copies are
/// checked on disk just now. Never opens file contents and never hydrates cloud placeholders.
/// </summary>
public interface IPreviewSourceResolver
{
    Task<SourceResolution> ResolveAsync(Guid itemId, CancellationToken cancellationToken = default);
}
