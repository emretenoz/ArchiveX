using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Infrastructure.Storage;

/// <summary>
/// Reads storage identity and facts from Windows (Phase 15, ADR-107/108). Every call that can touch a slow device runs on the thread
/// pool and is awaited with the storage-class timeout; a call Windows has not returned from is joined by later probes of the same
/// folder instead of starting another one, so a hung share holds at most one thread per folder. Nothing is written, no file is
/// opened for reading data, and folders are opened for attributes only (cloud placeholders are never recalled).
/// </summary>
public sealed class WindowsStorageInspector : IStorageInspector
{
    private static readonly int[] AccessDeniedCodes = [5, 86, 1244, 1326, 1327, 1330, 1331, 1909, 2202];
    private static readonly int[] AbsentCodes = [15, 21, 433, 1167, 1005];

    private readonly ConcurrentDictionary<string, Task<StorageProbe>> _inFlight = new(StringComparer.Ordinal);
    private readonly ILogger<WindowsStorageInspector> _logger;

    public WindowsStorageInspector(ILogger<WindowsStorageInspector> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Test seam: overrides the per-class timeout.</summary>
    internal TimeSpan? TimeoutOverride { get; set; }

    /// <summary>Test seam: replaces the blocking probe (simulates a hung or slow device without touching one).</summary>
    internal Func<string, StorageClass, StorageProbe>? ProbeOverride { get; set; }

    /// <summary>Probes still waiting for Windows (at most one per folder).</summary>
    internal int InFlight => _inFlight.Count;

    public uint GetDriveMask() => StorageNative.GetLogicalDrives();

    public async Task<StorageProbe> ProbeAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        string full;
        try
        {
            full = Path.GetFullPath(folder.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new StorageProbe(StorageReachability.FolderMissing, StorageIdentity.None, new StorageFacts()) { Detail = ex.Message };
        }

        var storageClass = ClassOf(full);
        var timeout = TimeoutOverride ?? StorageTimeouts.For(storageClass);
        var key = PathKey.From(full);
        var stopwatch = Stopwatch.StartNew();
        var task = JoinOrStart(key, full, storageClass);
        try
        {
            var probe = await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return probe with { Elapsed = stopwatch.Elapsed };
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Storage check of a {Class} folder did not answer within {Timeout}", storageClass, timeout);
            return new StorageProbe(StorageReachability.TimedOut, StorageIdentity.None, new StorageFacts { Class = storageClass })
            {
                Detail = "timeout",
                Elapsed = stopwatch.Elapsed,
            };
        }
    }

    /// <summary>
    /// Joins a probe of the same folder that is still running, or starts a new one. A probe that has already <b>finished</b> is never
    /// reused: its removal from <see cref="_inFlight"/> runs as a continuation on the thread pool and can lag behind under load, and
    /// handing out that old result would describe the folder as it was before (Phase 14 finding: a folder deleted and recreated
    /// reported its old identity as Verified, a renamed root still looked Available).
    /// </summary>
    private Task<StorageProbe> JoinOrStart(string key, string full, StorageClass storageClass)
    {
        var created = false;
        var task = _inFlight.GetOrAdd(key, _ =>
        {
            created = true;
            return StartProbe(key, full, storageClass);
        });
        if (!created && task.IsCompleted)
        {
            _inFlight.TryRemove(new KeyValuePair<string, Task<StorageProbe>>(key, task));
            task = _inFlight.GetOrAdd(key, _ => StartProbe(key, full, storageClass));
        }

        return task;
    }

    /// <summary>Test seam: a finished probe whose removal has not run yet (the race fixed by <see cref="JoinOrStart"/>).</summary>
    internal void InjectFinishedProbe(string path, StorageProbe probe) =>
        _inFlight[PathKey.From(Path.GetFullPath(path))] = Task.FromResult(probe);

    private Task<StorageProbe> StartProbe(string key, string full, StorageClass storageClass)
    {
        var probe = ProbeOverride ?? Probe;
        var task = Task.Run(() => Quietly(() => probe(full, storageClass)));
        _ = task.ContinueWith(_ => _inFlight.TryRemove(new KeyValuePair<string, Task<StorageProbe>>(key, task)), TaskScheduler.Default);
        return task;
    }

    public Task<IReadOnlyList<MountedVolume>> ListLocalVolumesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Quietly(ListVolumes), cancellationToken).WaitAsync(StorageTimeouts.Removable, cancellationToken);

    public async Task<IReadOnlyList<FolderIdentity>> GetFolderChainAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var full = Path.GetFullPath(folder.Trim());
        var timeout = TimeoutOverride ?? StorageTimeouts.For(ClassOf(full));
        try
        {
            return await Task.Run(() => Quietly(() => Chain(full)), cancellationToken).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return [];
        }
    }

    // ------------------------------------------------------------------ probing (thread pool)

    internal static StorageProbe Probe(string full, StorageClass storageClass)
    {
        var mountPoint = VolumePathOf(full);
        using var handle = OpenFolder(full);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return Unreachable(mountPoint, storageClass, error);
        }

        if (!StorageNative.GetAttributeTagInfo(handle, StorageNative.FileAttributeTagInfoClass, out var attributes, Marshal.SizeOf<StorageNative.FileAttributeTagInfo>()))
        {
            return Unreachable(mountPoint, storageClass, Marshal.GetLastPInvokeError());
        }

        if ((attributes.FileAttributes & StorageNative.AttributeDirectory) == 0)
        {
            return new StorageProbe(StorageReachability.FolderMissing, StorageIdentity.None, new StorageFacts { Class = storageClass, MountPoint = mountPoint })
            {
                Detail = "not a folder",
            };
        }

        var (serial, fileId) = IdentityOf(handle);
        var resolved = FinalPath(handle);
        var volume = mountPoint is null ? default : VolumeFacts(mountPoint);
        var facts = new StorageFacts
        {
            Class = storageClass,
            FileSystem = volume.FileSystem,
            IsReadOnly = volume.Flags is { } f ? (f & StorageNative.VolumeReadOnly) != 0 : null,
            IsCaseSensitive = volume.Flags is { } g ? (g & StorageNative.VolumeCaseSensitiveSearch) != 0 : null,
            UsesFileIds = storageClass is not StorageClass.Network && string.Equals(volume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase),
            MountPoint = mountPoint,
        };
        if (StorageNative.GetDiskFreeSpaceEx(SafeDirectory(full), out var free, out var total, out _))
        {
            facts = facts with
            {
                FreeBytes = (long)Math.Min(free, long.MaxValue),
                TotalBytes = total == 0 ? null : (long)Math.Min(total, long.MaxValue),
            };
        }

        var identity = new StorageIdentity
        {
            VolumeSerial = serial ?? volume.Serial,
            RootFileId = fileId,
            VolumeGuid = storageClass == StorageClass.Network || mountPoint is null ? null : VolumeGuidOf(mountPoint),
            FileSystem = volume.FileSystem,
            ResolvedKey = resolved is null ? null : SafeKey(resolved),
        };
        return new StorageProbe(StorageReachability.Reachable, identity, facts);
    }

    private static StorageProbe Unreachable(string? mountPoint, StorageClass storageClass, int error)
    {
        var facts = new StorageFacts { Class = storageClass, MountPoint = mountPoint };
        var detail = "win32:" + error.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (AccessDeniedCodes.Contains(error))
        {
            return new StorageProbe(StorageReachability.AccessDenied, StorageIdentity.None, facts) { Detail = detail };
        }

        if (error is 2 or 3 or 123 or 161)
        {
            // Not found: is the volume there? A drive letter that is not in the drive mask, or a volume root that does not
            // answer, means the device is absent; otherwise the folder is missing on a connected volume.
            if (mountPoint is not null && VolumeFacts(mountPoint) is { Serial: { } serial })
            {
                return new StorageProbe(StorageReachability.FolderMissing, StorageIdentity.None, facts) { Detail = detail, VolumeSerialOfMissingFolder = serial };
            }

            return new StorageProbe(storageClass == StorageClass.Network ? StorageReachability.Unreachable : StorageReachability.VolumeAbsent,
                StorageIdentity.None, facts) { Detail = detail };
        }

        if (AbsentCodes.Contains(error) && storageClass != StorageClass.Network)
        {
            return new StorageProbe(StorageReachability.VolumeAbsent, StorageIdentity.None, facts) { Detail = detail };
        }

        return new StorageProbe(StorageReachability.Unreachable, StorageIdentity.None, facts) { Detail = detail };
    }

    private static List<FolderIdentity> Chain(string full)
    {
        var chain = new List<FolderIdentity>();
        string? current = Path.TrimEndingDirectorySeparator(full);
        for (var depth = 0; depth < 128 && current is not null; depth++)
        {
            using (var handle = OpenFolder(current))
            {
                if (handle.IsInvalid)
                {
                    break;
                }

                var (serial, fileId) = IdentityOf(handle);
                if (serial is null || fileId is null)
                {
                    break;
                }

                chain.Add(new FolderIdentity(serial.Value, fileId));
            }

            current = Path.GetDirectoryName(current);
        }

        return chain;
    }

    private static IReadOnlyList<MountedVolume> ListVolumes()
    {
        var result = new List<MountedVolume>();
        var name = new char[64];
        var find = StorageNative.FindFirstVolume(name, (uint)name.Length);
        if (find == -1)
        {
            return result;
        }

        try
        {
            do
            {
                var volume = TrimNul(name);
                var storageClass = ClassFromDriveType(StorageNative.GetDriveType(volume));
                var serial = VolumeFacts(volume).Serial;
                foreach (var mount in MountPointsOf(volume))
                {
                    result.Add(new MountedVolume(mount, serial, volume, storageClass));
                }
            }
            while (StorageNative.FindNextVolume(find, name, (uint)name.Length));
        }
        finally
        {
            StorageNative.FindVolumeClose(find);
        }

        return result;
    }

    // ------------------------------------------------------------------ helpers

    internal static StorageClass ClassOf(string full)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal) && !full.StartsWith(@"\\?\", StringComparison.Ordinal) && !full.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return StorageClass.Network;
        }

        var root = Path.GetPathRoot(full);
        return string.IsNullOrEmpty(root) ? StorageClass.Unknown : ClassFromDriveType(StorageNative.GetDriveType(root));
    }

    private static StorageClass ClassFromDriveType(uint type) => type switch
    {
        StorageNative.DriveFixed => StorageClass.Fixed,
        StorageNative.DriveRemovable => StorageClass.Removable,
        StorageNative.DriveRemote => StorageClass.Network,
        StorageNative.DriveCdRom => StorageClass.Optical,
        StorageNative.DriveRamDisk => StorageClass.Virtual,
        _ => StorageClass.Unknown,
    };

    private static SafeFileHandle OpenFolder(string full) =>
        StorageNative.CreateFile(ExtendedPath(full), StorageNative.FileReadAttributes, StorageNative.ShareAll, 0,
            StorageNative.OpenExisting, StorageNative.FlagBackupSemantics, 0);

    /// <summary>Volume serial (64-bit where the file system reports it) and the 128-bit file ID of an open handle, as hex.</summary>
    internal static (ulong? Serial, string? FileId) IdentityOf(SafeFileHandle handle)
    {
        if (StorageNative.GetFileIdInfo(handle, StorageNative.FileIdInfoClass, out var info, 24) && info.FileId is { Length: 16 } id)
        {
            return (info.VolumeSerialNumber, IsZero(id) ? null : Convert.ToHexString(id));
        }

        if (StorageNative.GetFileInformationByHandle(handle, out var legacy))
        {
            var bytes = new byte[16];
            BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), legacy.FileIndexLow);
            BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), legacy.FileIndexHigh);
            return (legacy.VolumeSerialNumber, IsZero(bytes) ? null : Convert.ToHexString(bytes));
        }

        return (null, null);
    }

    private static bool IsZero(byte[] bytes) => bytes.All(b => b == 0);

    /// <summary>
    /// The volume root the folder is reached through. For a <c>subst</c> drive or another alias Windows may name the underlying
    /// volume (<c>C:\</c>), which is not a prefix of the path; the path's own root (<c>X:\</c>) is used then, so "the folder's path
    /// below its root" stays meaningful.
    /// </summary>
    private static string? VolumePathOf(string full)
    {
        var buffer = new char[Math.Max(full.Length + 2, 64)];
        var volume = StorageNative.GetVolumePathName(full, buffer, (uint)buffer.Length) ? TrimNul(buffer) : null;
        // Only a real mount point (one that names a volume) counts; for subst drives Windows can return the folder itself.
        return volume is not null && full.StartsWith(volume.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && VolumeGuidOf(volume) is not null
            ? volume
            : Path.GetPathRoot(full);
    }

    private static string? VolumeGuidOf(string mountPoint)
    {
        var buffer = new char[64];
        var root = mountPoint.EndsWith('\\') ? mountPoint : mountPoint + "\\";
        return StorageNative.GetVolumeNameForVolumeMountPoint(root, buffer, (uint)buffer.Length) ? TrimNul(buffer) : null;
    }

    private static (ulong? Serial, string? FileSystem, uint? Flags) VolumeFacts(string mountPoint)
    {
        var fs = new char[64];
        var root = mountPoint.EndsWith('\\') ? mountPoint : mountPoint + "\\";
        return StorageNative.GetVolumeInformation(root, null, 0, out var serial, out _, out var flags, fs, (uint)fs.Length)
            ? (serial, TrimNul(fs), flags)
            : (null, null, null);
    }

    private static List<string> MountPointsOf(string volumeGuid)
    {
        var buffer = new char[256];
        while (true)
        {
            if (StorageNative.GetVolumePathNamesForVolumeName(volumeGuid, buffer, (uint)buffer.Length, out var needed))
            {
                return new string(buffer, 0, (int)Math.Min(needed, (uint)buffer.Length)).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
            }

            if (Marshal.GetLastPInvokeError() != StorageNative.ErrorMoreData || needed <= buffer.Length || needed > 32_768)
            {
                return [];
            }

            buffer = new char[needed];
        }
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[512];
        while (true)
        {
            var length = StorageNative.GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                return null;
            }

            if (length < buffer.Length)
            {
                var text = new string(buffer, 0, (int)length);
                if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    return @"\\" + text[8..];
                }

                return text.StartsWith(@"\\?\", StringComparison.Ordinal) ? text[4..] : text;
            }

            if (length > 32_768)
            {
                return null;
            }

            buffer = new char[length + 1];
        }
    }

    private static string? SafeKey(string path)
    {
        try
        {
            return PathKey.From(path);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string SafeDirectory(string full) => full.EndsWith('\\') ? full : full + "\\";

    private static string TrimNul(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    internal static string ExtendedPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    /// <summary>Runs a volume call with critical-error dialogs suppressed for this thread (an empty card reader must not show "Insert a disk").</summary>
    private static T Quietly<T>(Func<T> work)
    {
        var changed = StorageNative.SetThreadErrorMode(StorageNative.QuietErrorMode, out var previous);
        try
        {
            return work();
        }
        catch (Win32Exception)
        {
            throw new IOException("A storage query failed.");
        }
        finally
        {
            if (changed)
            {
                StorageNative.SetThreadErrorMode(previous, out _);
            }
        }
    }
}
