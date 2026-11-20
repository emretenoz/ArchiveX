using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Sources;

/// <summary>What a probe of a folder found (Phase 15, ADR-108).</summary>
public enum StorageReachability
{
    /// <summary>The folder exists and its attributes could be read.</summary>
    Reachable = 0,

    /// <summary>The volume (drive letter, mount point or share) is not there at all.</summary>
    VolumeAbsent = 1,

    /// <summary>The volume answers but the folder does not exist on it.</summary>
    FolderMissing = 2,

    /// <summary>Windows denied access (permissions, share authentication).</summary>
    AccessDenied = 3,

    /// <summary>A network path did not answer or failed with a network error.</summary>
    Unreachable = 4,

    /// <summary>The check did not finish within the storage class timeout (slow or hung storage).</summary>
    TimedOut = 5,
}

/// <summary>Capacity and capability facts. Every value may be unknown (null): nothing is assumed when Windows does not report it.</summary>
public sealed record StorageFacts
{
    public StorageClass Class { get; init; }

    public string? FileSystem { get; init; }

    public long? TotalBytes { get; init; }

    public long? FreeBytes { get; init; }

    public bool? IsReadOnly { get; init; }

    public bool? IsCaseSensitive { get; init; }

    /// <summary>The file system reports stable per-file IDs that ArchiveX uses to recognise renamed files (local NTFS only, ADR-110).</summary>
    public bool UsesFileIds { get; init; }

    /// <summary>The folder ArchiveX would open first on this volume (drive root, mount point or <c>\\server\share\</c>).</summary>
    public string? MountPoint { get; init; }
}

/// <summary>Result of one probe. <see cref="Identity"/> is filled only when <see cref="Reachability"/> is Reachable.</summary>
public sealed record StorageProbe(StorageReachability Reachability, StorageIdentity Identity, StorageFacts Facts)
{
    /// <summary>Win32 error or short reason when not reachable (no credentials, no file contents).</summary>
    public string? Detail { get; init; }

    /// <summary>For <see cref="StorageReachability.FolderMissing"/>: identity of the volume that answered (serial only).</summary>
    public ulong? VolumeSerialOfMissingFolder { get; init; }

    public TimeSpan Elapsed { get; init; }

    public bool IsReachable => Reachability == StorageReachability.Reachable;
}

/// <summary>A local volume mounted now (for finding a disconnected source under another drive letter).</summary>
public sealed record MountedVolume(string MountPoint, ulong? Serial, string? VolumeGuid, StorageClass Class);

/// <summary>
/// Windows storage facts, always with bounded waiting (ADR-108). Probes never write anything, never open file contents and never
/// recall cloud placeholders; they never mount or connect anything (Windows handles share credentials).
/// </summary>
public interface IStorageInspector
{
    /// <summary>Checks a folder: reachable, identity and facts. Waits at most <see cref="StorageTimeouts.For"/> of its class.</summary>
    Task<StorageProbe> ProbeAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>Local volumes mounted now (drive letters and folder mount points), without network drives. Bounded by a timeout.</summary>
    Task<IReadOnlyList<MountedVolume>> ListLocalVolumesAsync(CancellationToken cancellationToken = default);

    /// <summary>A cheap fingerprint of the set of drive letters (changes when a drive is connected, removed or remapped).</summary>
    uint GetDriveMask();

    /// <summary>
    /// The file IDs of <paramref name="folder"/> and each of its parent folders up to the volume root, with the volume serial —
    /// so two spellings of a location (drive letter, UNC, <c>subst</c>, mount point) can be compared by what they are. Empty when
    /// the folder cannot be opened in time.
    /// </summary>
    Task<IReadOnlyList<FolderIdentity>> GetFolderChainAsync(string folder, CancellationToken cancellationToken = default);
}

/// <summary>One folder in a chain: volume serial and folder file ID (hex).</summary>
public sealed record FolderIdentity(ulong Serial, string FileId);

/// <summary>Per-storage-class waiting limits (ADR-108). Exceeding them is reported as <see cref="StorageReachability.TimedOut"/>.</summary>
public static class StorageTimeouts
{
    public static TimeSpan Local { get; } = TimeSpan.FromSeconds(5);

    public static TimeSpan Removable { get; } = TimeSpan.FromSeconds(10);

    public static TimeSpan Network { get; } = TimeSpan.FromSeconds(15);

    public static TimeSpan For(StorageClass storageClass) => storageClass switch
    {
        StorageClass.Network => Network,
        StorageClass.Removable or StorageClass.Optical => Removable,
        StorageClass.Fixed or StorageClass.Virtual => Local,
        _ => Network, // unknown: assume the slowest
    };

    /// <summary>
    /// Time before re-checking a source that is not available (ADR-108): network shares back off from 30 s to 10 min;
    /// local drives are re-checked when the set of drive letters changes, and every 10 minutes otherwise.
    /// </summary>
    public static TimeSpan RetryDelay(StorageClass storageClass, int failures)
    {
        if (storageClass != StorageClass.Network)
        {
            return TimeSpan.FromMinutes(10);
        }

        var seconds = 30 * Math.Pow(2, Math.Clamp(failures - 1, 0, 5));
        return TimeSpan.FromSeconds(Math.Min(seconds, 600));
    }

    /// <summary>Re-check interval for an available source: catches a quietly disconnected share or a swapped drive.</summary>
    public static TimeSpan HealthInterval(StorageClass storageClass) =>
        storageClass == StorageClass.Network ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(5);
}

/// <summary>Classifies I/O errors that mean "the storage went away" (unplugged drive, dropped network) rather than "this file".</summary>
public static class StorageErrors
{
    private static readonly HashSet<int> Disconnect =
    [
        3,    // ERROR_PATH_NOT_FOUND (whole drive gone: confirmed by a root probe before it counts)
        15,   // ERROR_INVALID_DRIVE
        21,   // ERROR_NOT_READY
        51,   // ERROR_REM_NOT_LIST
        53,   // ERROR_BAD_NETPATH
        55,   // ERROR_DEV_NOT_EXIST
        59,   // ERROR_UNEXP_NET_ERR
        64,   // ERROR_NETNAME_DELETED
        67,   // ERROR_BAD_NET_NAME
        121,  // ERROR_SEM_TIMEOUT
        433,  // ERROR_NO_SUCH_DEVICE
        483,  // ERROR_DEVICE_HARDWARE_ERROR
        1117, // ERROR_IO_DEVICE
        1167, // ERROR_DEVICE_NOT_CONNECTED
        1231, // ERROR_NETWORK_UNREACHABLE
        1232, // ERROR_HOST_UNREACHABLE
        1236, // ERROR_CONNECTION_ABORTED
        2250, // ERROR_NOT_CONNECTED
    ];

    /// <summary>The Win32 error code carried by an I/O exception (HRESULT 0x8007xxxx), or null.</summary>
    public static int? Win32Code(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var hr = exception.HResult;
        return (hr & 0xFFFF_0000) == 0x8007_0000 ? hr & 0xFFFF : exception is DirectoryNotFoundException ? 3 : null;
    }

    /// <summary>
    /// True when the error may mean the storage disappeared. The caller confirms with a probe of the root before treating it as a
    /// disconnect: a missing folder inside a connected drive is an ordinary per-folder error.
    /// </summary>
    public static bool MayBeDisconnect(Exception exception) =>
        exception is IOException && Win32Code(exception) is { } code && Disconnect.Contains(code);
}
