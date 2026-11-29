using System.Globalization;

namespace ArchiveX.Domain.Library;

/// <summary>
/// What kind of storage holds a source (Phase 15, ADR-107). Read from Windows (drive type, network redirector), never guessed from
/// a drive letter. Values are persisted (<c>Sources.storage_class</c>) and pinned by tests.
/// </summary>
public enum StorageClass
{
    Unknown = 0,

    /// <summary>A fixed local disk (internal SSD/HDD; Windows reports most USB SSD/HDD enclosures as fixed too).</summary>
    Fixed = 1,

    /// <summary>Removable media (USB flash drives, memory cards).</summary>
    Removable = 2,

    /// <summary>A network share reached by UNC path or a mapped drive letter (SMB through the Windows redirector).</summary>
    Network = 3,

    /// <summary>CD/DVD/BD media.</summary>
    Optical = 4,

    /// <summary>A RAM disk or other virtual volume.</summary>
    Virtual = 5,
}

/// <summary>
/// Source-level storage state (Phase 15). Separate from <see cref="AvailabilityStatus"/>, which describes one file: a source state
/// explains <em>why</em> its files cannot be reached. None of these states ever means "deleted". Values are persisted
/// (<c>Sources.storage_state</c>) and pinned.
/// </summary>
public enum SourceState
{
    /// <summary>Not checked yet (new database, or upgraded from schema 7).</summary>
    Unknown = 0,

    /// <summary>Reachable, and the storage is the one that was registered.</summary>
    Available = 1,

    /// <summary>The drive (volume) is not connected.</summary>
    Offline = 2,

    /// <summary>A network share did not answer (server off, network down, timeout).</summary>
    Unreachable = 3,

    /// <summary>The folder exists but Windows denies access (permissions, authentication).</summary>
    AccessDenied = 4,

    /// <summary>The registered drive is connected but the folder is not there (renamed, moved or deleted folder).</summary>
    FolderMissing = 5,

    /// <summary>
    /// Something answers at the registered path but it is not the registered storage (another device got the drive letter, the disk
    /// was reformatted, the folder was recreated, a share points elsewhere). Nothing is scanned until the user decides.
    /// </summary>
    IdentityMismatch = 6,

    /// <summary>The user removed the folder from ArchiveX while it still had catalogued files; those went to Trash. Files untouched.</summary>
    Removed = 7,
}

/// <summary>
/// Facts that identify a registered folder independently of the letter or path it is reached by (Phase 15, ADR-107):
/// the volume serial number Windows reports for the folder's volume (64-bit where the file system provides it), the folder's own
/// file ID on that volume (128-bit, hex), the volume GUID path (local volumes on this PC only), the file-system name, and the
/// final path Windows resolved the folder to (links, <c>subst</c> and mapped drives resolved) as a <see cref="PathKey"/>.
/// Any part may be unknown: some network servers and file systems do not report it.
/// </summary>
public sealed record StorageIdentity
{
    public ulong? VolumeSerial { get; init; }

    public string? RootFileId { get; init; }

    public string? VolumeGuid { get; init; }

    public string? FileSystem { get; init; }

    public string? ResolvedKey { get; init; }

    public static StorageIdentity None { get; } = new();

    /// <summary>True when nothing that could identify the storage was recorded.</summary>
    public bool IsEmpty => VolumeSerial is null && RootFileId is null;

    /// <summary>Serial in the hexadecimal form Windows tools show (for display and logs).</summary>
    public string? SerialText => VolumeSerial?.ToString("X", CultureInfo.InvariantCulture);
}

/// <summary>Result of comparing the recorded identity of a source with what is found at a path now.</summary>
public enum IdentityMatch
{
    /// <summary>Nothing was recorded (a source registered before Phase 15): the observed identity is adopted.</summary>
    NotRecorded = 0,

    /// <summary>Same volume serial and the same folder file ID (or the file system reports no file IDs and the serial matches).</summary>
    Verified = 1,

    /// <summary>Same volume, but the folder is a different folder (recreated, restored from a copy). The user decides.</summary>
    Uncertain = 2,

    /// <summary>A different volume (another device, a reformatted disk, another share). The user decides.</summary>
    Different = 3,

    /// <summary>Something was recorded but nothing could be read now (for example a server that reports no serial).</summary>
    Unknown = 4,
}

public static class StorageIdentities
{
    /// <summary>
    /// Conservative comparison (ADR-107). Only <see cref="IdentityMatch.Verified"/> and <see cref="IdentityMatch.NotRecorded"/> let
    /// ArchiveX scan or re-associate a source on its own; every other result waits for the user. The volume GUID is not compared:
    /// it is specific to one PC and only used to find where a volume is mounted now.
    /// </summary>
    public static IdentityMatch Compare(StorageIdentity recorded, StorageIdentity observed)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(observed);

        if (recorded.IsEmpty)
        {
            return IdentityMatch.NotRecorded;
        }

        if (recorded.VolumeSerial is { } rs && observed.VolumeSerial is { } os && !SameSerial(rs, os))
        {
            return IdentityMatch.Different;
        }

        if (recorded.RootFileId is { } rid && observed.RootFileId is { } oid)
        {
            if (!string.Equals(rid, oid, StringComparison.OrdinalIgnoreCase))
            {
                return IdentityMatch.Uncertain;
            }

            // Same folder ID. Without serials on both sides the ID alone could come from another volume.
            return recorded.VolumeSerial is not null && observed.VolumeSerial is not null ? IdentityMatch.Verified : IdentityMatch.Uncertain;
        }

        if (recorded.VolumeSerial is not null && observed.VolumeSerial is not null)
        {
            // The serial matches but a folder ID is missing on one side (the file system or server reports none).
            return recorded.RootFileId is null || observed.RootFileId is null ? IdentityMatch.Verified : IdentityMatch.Uncertain;
        }

        return IdentityMatch.Unknown;
    }

    /// <summary>
    /// Safety re-audit SR-01: true only when both sides carry a volume serial and a folder file id and both match. <see cref="Compare"/>
    /// also says Verified when the serial matches and a folder id is missing — enough to keep scanning a folder at its own path, never
    /// enough to take a folder at <em>another</em> path for this one (any folder on that volume would match).
    /// </summary>
    public static bool ProvesSameFolder(StorageIdentity recorded, StorageIdentity observed) =>
        Compare(recorded, observed) == IdentityMatch.Verified && recorded.RootFileId is not null && observed.RootFileId is not null;

    /// <summary>
    /// Serials match when equal, or when one side only has the 32-bit serial (older Windows APIs and some servers) and it equals the
    /// low 32 bits of the other (NTFS reports a 64-bit serial whose low half is the familiar 32-bit one).
    /// </summary>
    public static bool SameSerial(ulong a, ulong b) =>
        a == b || ((a <= uint.MaxValue || b <= uint.MaxValue) && (uint)a == (uint)b);

    /// <summary>True for states in which the source's files cannot be read now (temporary: never a reason to delete anything).</summary>
    public static bool IsUnavailable(SourceState state) =>
        state is SourceState.Offline or SourceState.Unreachable or SourceState.AccessDenied or SourceState.IdentityMismatch;
}
