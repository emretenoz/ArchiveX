using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ArchiveX.Application.FileOperations;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Storage.FileOperations;

/// <summary>
/// Windows primitives for file operations (ADR-145, ADR-147). Every check and every change goes through a handle opened with
/// <c>FILE_FLAG_OPEN_REPARSE_POINT</c>, so a link is reported (never followed) and a rename or delete acts on the file whose
/// identity was just read — not on whatever a second path lookup would find. There is no overwrite and no recursive delete here, and
/// the only permanent delete is of a file ArchiveX created (its staging file, or its own verified copy during a roll-back).
/// </summary>
public sealed class WindowsFileOperationFileSystem : IFileOperationFileSystem
{
    /// <summary>The shell's Recycle Bin call takes classic paths only.</summary>
    public const int MaxShellPath = 259;

    private readonly ConcurrentDictionary<string, bool> _recycleBins = new(StringComparer.OrdinalIgnoreCase);

    public FileFacts Probe(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var handle = Native.CreateFile(ExtendedPath(Path.GetFullPath(path)), Native.FileReadAttributes, Native.ShareAll, 0, Native.OpenExisting,
            Native.FlagOpenReparsePoint | Native.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is Native.ErrorFileNotFound or Native.ErrorPathNotFound or Native.ErrorInvalidName or Native.ErrorBadNetName)
            {
                return FileFacts.Absent;
            }

            throw ToException(error, path);
        }

        return FactsOf(handle, path);
    }

    public VolumeFacts? GetVolume(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var buffer = new char[Math.Max(full.Length + 2, 260)];
        if (!Native.GetVolumePathName(ExtendedPath(full), buffer, (uint)buffer.Length))
        {
            return null;
        }

        var volumePath = StripPrefix(new string(buffer).TrimEnd('\0'));
        var type = Native.GetDriveType(volumePath);
        long? serial = null;
        var readOnly = false;
        if (Native.GetVolumeInformation(volumePath, null, 0, out var s, out _, out var flags, null, 0))
        {
            serial = s;
            readOnly = (flags & Native.VolumeReadOnly) != 0;
        }

        long? free = Native.GetDiskFreeSpaceEx(ExtendedPath(Directory.Exists(full) ? full : volumePath), out var available, out _, out _) ? (long)available : null;
        return new VolumeFacts(volumePath, serial, type == Native.DriveRemote || volumePath.StartsWith(@"\\", StringComparison.Ordinal),
            type == Native.DriveFixed, readOnly, free);
    }

    public bool CanRecycle(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (full.Length > MaxShellPath || full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        // Only local fixed drives: on removable and network drives Windows deletes permanently instead of recycling (ADR-145).
        var volume = GetVolume(full);
        if (volume is null || !volume.IsFixed || volume.IsNetwork)
        {
            return false;
        }

        if (!_recycleBins.GetOrAdd(volume.VolumePath, static root =>
            {
                var info = new Native.ShQueryRbInfo { Size = Marshal.SizeOf<Native.ShQueryRbInfo>() };
                return Native.SHQueryRecycleBin(root, ref info) == 0;
            }))
        {
            return false;
        }

        // CHECK2-024: settings that make Windows delete instead of recycle are read first, so the shell's prompt is never the only guard.
        var size = File.Exists(full) ? new FileInfo(full).Length : 0;
        long? total = Native.GetDiskFreeSpaceEx(ExtendedPath(volume.VolumePath), out _, out var totalBytes, out _) ? (long)totalBytes : null;
        return RecyclePolicy.Refusal(VolumeGuid(volume.VolumePath), size, total) is null;
    }

    /// <summary>The Recycle Bin settings reader (replaceable in tests).</summary>
    public RecycleBinPolicy RecyclePolicy { get; init; } = new();

    private static string? VolumeGuid(string volumePath)
    {
        var buffer = new char[64];
        if (!Native.GetVolumeNameForVolumeMountPoint(volumePath.EndsWith('\\') ? volumePath : volumePath + "\\", buffer, (uint)buffer.Length))
        {
            return null;
        }

        var name = new string(buffer).TrimEnd('\0');
        var open = name.IndexOf('{', StringComparison.Ordinal);
        var close = name.IndexOf('}', StringComparison.Ordinal);
        return open >= 0 && close > open ? name[open..(close + 1)] : null;
    }

    public Stream OpenSource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Read sharing only: no other program can write the file while it is copied, so the copy is of one consistent state.
        var handle = Native.CreateFile(ExtendedPath(Path.GetFullPath(path)), Native.GenericRead, Native.ShareRead, 0, Native.OpenExisting,
            Native.FlagOpenReparsePoint | Native.FlagSequentialScan, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw ToException(error, path);
        }

        try
        {
            var facts = FactsOf(handle, path);
            if (!facts.IsRegularFile)
            {
                throw new UnauthorizedAccessException($"'{path}' is not a regular local file (link, placeholder or folder); it is not read.");
            }

            return new FileStream(handle, FileAccess.Read, bufferSize: 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public Stream CreateStaging(string path, long size) => new FileStream(path, new FileStreamOptions
    {
        Mode = FileMode.CreateNew, // never opens or follows an existing entry of that name
        Access = FileAccess.Write,
        Share = FileShare.None,
        BufferSize = 0,
        Options = FileOptions.SequentialScan,
        PreallocationSize = Math.Max(0, size),
    });

    public void MoveNoReplace(string source, string destination, string? expectedFileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var from = source;
        var to = destination;
        using var handle = Native.CreateFile(ExtendedPath(Path.GetFullPath(from)), Native.Delete | Native.FileReadAttributes | Native.Synchronize, Native.ShareAll, 0,
            Native.OpenExisting, Native.FlagOpenReparsePoint | Native.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            throw ToException(Marshal.GetLastPInvokeError(), from);
        }

        var facts = FactsOf(handle, from);
        if (!facts.IsRegularFile)
        {
            throw new UnauthorizedAccessException($"'{from}' is a folder, link or placeholder and is not moved.");
        }

        if (expectedFileId is not null && !string.Equals(facts.FileId, expectedFileId, StringComparison.Ordinal))
        {
            throw new FileIdentityException($"'{from}' is not the file that was checked (its file id changed).");
        }

        Rename(handle, NtPath(Path.GetFullPath(to)), from, to);
    }

    public RecycleResult Recycle(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (!CanRecycle(full))
        {
            return RecycleResult.Unavailable;
        }

        // The shell's file operation runs on its own single-threaded apartment thread (shell COM objects expect one). Flags: allow undo
        // (Recycle Bin), no confirmation for the normal case, no progress or error UI, and FOF_WANTNUKEWARNING: if the file cannot be
        // recycled (for example too large) Windows asks before deleting it permanently instead of doing so silently.
        RecycleResult result = RecycleResult.Unavailable;
        Exception? failure = null;
        var started = DateTime.UtcNow;
        var thread = new Thread(() =>
        {
            try
            {
                var op = new Native.ShFileOpStruct
                {
                    Func = Native.FoDelete,
                    From = full + "\0\0",
                    Flags = Native.FofAllowUndo | Native.FofNoConfirmation | Native.FofSilent | Native.FofNoErrorUi | Native.FofWantNukeWarning,
                };
                var code = Native.SHFileOperation(ref op);
                if (op.AnyOperationsAborted)
                {
                    result = RecycleResult.Declined;
                }
                else if (code != 0)
                {
                    failure = new IOException($"'{full}' could not be sent to the Recycle Bin (shell error 0x{code:X}).");
                }
                else
                {
                    result = RecycleResult.Recycled;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or ExternalException or IOException)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "ArchiveX Recycle Bin",
        };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw failure;
        }

        // Check #2 final re-audit (RA-06): "the shell says it worked" is not proof. The file must now be in this drive's Recycle Bin;
        // otherwise Windows deleted it (a setting ArchiveX could not see), and the caller reports that instead of "recycled". The bin is
        // the one of the file's volume: a volume mounted in a folder (C:\Mounts\Arşiv) keeps its own $Recycle.Bin there, not on C:\.
        if (result == RecycleResult.Recycled && !File.Exists(full)
            && !RecycleBinPolicy.InRecycleBin(full, started, GetVolume(Path.GetDirectoryName(full)!)?.VolumePath is { Length: > 0 } volume ? RecycleBinPolicy.UserBinFolderOn(volume) : null))
        {
            return RecycleResult.NotFoundInRecycleBin;
        }

        return result;
    }

    public bool DeleteOwnFile(string path, string? expectedFileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var handle = Native.CreateFile(ExtendedPath(Path.GetFullPath(path)), Native.Delete | Native.FileReadAttributes, Native.ShareAll, 0,
            Native.OpenExisting, Native.FlagOpenReparsePoint | Native.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is Native.ErrorFileNotFound or Native.ErrorPathNotFound)
            {
                return false;
            }

            throw ToException(error, path);
        }

        var facts = FactsOf(handle, path);
        if (!facts.IsRegularFile || (expectedFileId is not null && !string.Equals(facts.FileId, expectedFileId, StringComparison.Ordinal)))
        {
            return false; // a link, a folder, or not the file ArchiveX created: left alone
        }

        byte delete = 1;
        if (!Native.SetFileDisposition(handle, Native.FileDispositionInfoClass, ref delete, 1))
        {
            throw ToException(Marshal.GetLastPInvokeError(), path);
        }

        return true;
    }

    // ------------------------------------------------------------------ helpers

    private static FileFacts FactsOf(SafeFileHandle handle, string path)
    {
        if (!Native.GetFileInformationByHandle(handle, out var info))
        {
            throw ToException(Marshal.GetLastPInvokeError(), path);
        }

        uint tag = 0;
        var reparse = (info.FileAttributes & Native.AttributeReparsePoint) != 0;
        if (reparse && Native.GetFileInformationByHandleEx(handle, Native.FileAttributeTagInfoClass, out var tagInfo, Marshal.SizeOf<Native.FileAttributeTagInfo>()))
        {
            tag = tagInfo.ReparseTag;
        }

        var directory = (info.FileAttributes & Native.AttributeDirectory) != 0;
        var size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        var write = DateTime.FromFileTimeUtc(((long)info.LastWriteHigh << 32) | info.LastWriteLow);
        var fileId = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;

        // CHECK2-025: FAT, FAT32 and exFAT have no stable file ids (an id follows the directory entry and can be reused), so none is
        // reported there: identity-dependent steps then fall back to size and time and never delete on an id match alone.
        if (fileId != 0 && !HasStableFileIds(handle, info.VolumeSerialNumber))
        {
            fileId = 0;
        }

        return new FileFacts(true, directory, reparse, reparse && tag is Native.TagMountPoint or Native.TagSymlink, directory ? 0 : size,
            TruncateToMilliseconds(write), fileId == 0 ? null : fileId.ToString("X16", CultureInfo.InvariantCulture), info.VolumeSerialNumber);
    }

    private static readonly ConcurrentDictionary<uint, bool> StableIds = new();

    private static bool HasStableFileIds(SafeFileHandle handle, uint serial) =>
        StableIds.GetOrAdd(serial, _ =>
        {
            var fs = new char[32];
            return !Native.GetVolumeInformationByHandle(handle, null, 0, 0, 0, 0, fs, (uint)fs.Length)
                || !IsFatFamily(new string(fs).TrimEnd('\0'));
        });

    internal static bool IsFatFamily(string fileSystem) =>
        fileSystem.Equals("FAT", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase)
        || fileSystem.Equals("exFAT", StringComparison.OrdinalIgnoreCase) || fileSystem.Equals("FAT12", StringComparison.OrdinalIgnoreCase);

    /// <summary>The catalog stores write times in milliseconds (as the scanner does); comparisons use the same precision.</summary>
    public static DateTimeOffset TruncateToMilliseconds(DateTime utc) =>
        new(new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc));

    private static void Rename(SafeFileHandle handle, string ntTarget, string source, string target)
    {
        // FILE_RENAME_INFORMATION: { BOOLEAN ReplaceIfExists (padded) = FALSE; HANDLE RootDirectory; ULONG FileNameLength; WCHAR FileName[] }
        var name = Encoding.Unicode.GetBytes(ntTarget);
        var nameOffset = IntPtr.Size * 2 + sizeof(uint);
        var size = nameOffset + name.Length + sizeof(char);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++)
            {
                Marshal.WriteByte(buffer, i, 0);
            }

            Marshal.WriteIntPtr(buffer, IntPtr.Size, IntPtr.Zero);
            Marshal.WriteInt32(buffer, IntPtr.Size * 2, name.Length);
            Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
            var status = Native.NtSetInformationFile(handle, out _, buffer, (uint)size, Native.FileRenameInformationClass);
            if (status < 0)
            {
                var error = Native.RtlNtStatusToDosError(status);
                throw error switch
                {
                    Native.ErrorAlreadyExists or Native.ErrorFileExists => new IOException($"'{target}' already exists.", HResultOf(error)),
                    _ => ToException(error, source),
                };
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int HResultOf(int error) => unchecked((int)(0x8007_0000 | (uint)error));

    private static Exception ToException(int error, string path) => error switch
    {
        Native.ErrorFileNotFound => new FileNotFoundException($"'{path}' was not found.", path),
        Native.ErrorPathNotFound => new DirectoryNotFoundException($"A folder in '{path}' was not found."),
        Native.ErrorAccessDenied => new UnauthorizedAccessException($"Access to '{path}' is denied."),
        _ => new IOException($"'{path}': {new Win32Exception(error).Message}", HResultOf(error)),
    };

    private static string ExtendedPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    private static string StripPrefix(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    private static string NtPath(string fullPath) =>
        fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + fullPath[2..] : @"\??\" + fullPath;

    private static class Native
    {
        public const uint GenericRead = 0x8000_0000;
        public const uint Delete = 0x0001_0000;
        public const uint FileReadAttributes = 0x0080;
        public const uint Synchronize = 0x0010_0000;
        public const uint ShareRead = 0x1;
        public const uint ShareAll = 0x1 | 0x2 | 0x4;
        public const uint OpenExisting = 3;
        public const uint FlagOpenReparsePoint = 0x0020_0000;
        public const uint FlagBackupSemantics = 0x0200_0000;
        public const uint FlagSequentialScan = 0x0800_0000;
        public const uint AttributeDirectory = 0x10;
        public const uint AttributeReparsePoint = 0x400;
        public const uint TagMountPoint = 0xA000_0003;
        public const uint TagSymlink = 0xA000_000C;
        public const uint VolumeReadOnly = 0x0008_0000;
        public const uint DriveFixed = 3;
        public const uint DriveRemote = 4;
        public const int FileAttributeTagInfoClass = 9;
        public const int FileDispositionInfoClass = 4;
        public const int FileRenameInformationClass = 10;
        public const int ErrorFileNotFound = 2;
        public const int ErrorPathNotFound = 3;
        public const int ErrorAccessDenied = 5;
        public const int ErrorFileExists = 80;
        public const int ErrorBadNetName = 67;
        public const int ErrorInvalidName = 123;
        public const int ErrorAlreadyExists = 183;
        public const uint FoDelete = 3;
        public const ushort FofSilent = 0x0004;
        public const ushort FofNoConfirmation = 0x0010;
        public const ushort FofAllowUndo = 0x0040;
        public const ushort FofNoErrorUi = 0x0400;
        public const ushort FofWantNukeWarning = 0x4000;

        [StructLayout(LayoutKind.Sequential)]
        public struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public uint CreationLow;
            public uint CreationHigh;
            public uint AccessLow;
            public uint AccessHigh;
            public uint LastWriteLow;
            public uint LastWriteHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FileAttributeTagInfo
        {
            public uint FileAttributes;
            public uint ReparseTag;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ShFileOpStruct
        {
            public nint Hwnd;
            public uint Func;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string From;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? To;
            public ushort Flags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool AnyOperationsAborted;
            public nint NameMappings;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string? ProgressTitle;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ShQueryRbInfo
        {
            public int Size;
            public long SizeBytes;
            public long NumItems;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IoStatusBlock
        {
            public nint Status;
            public nint Information;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, nint templateFile);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileAttributeTagInfo info, int size);

        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFileDisposition(SafeFileHandle file, int infoClass, ref byte deleteFile, int size);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumePathName(string fileName, [Out] char[] volumePathName, uint bufferLength);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeInformationByHandle(SafeFileHandle file, char[]? volumeName, uint volumeNameSize, nint serial, nint maxComponent,
            nint flags, char[] fileSystemName, uint fileSystemNameSize);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, char[] volumeName, uint size);

        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetVolumeInformation(string rootPathName, char[]? volumeNameBuffer, uint volumeNameSize, out uint volumeSerialNumber,
            out uint maximumComponentLength, out uint fileSystemFlags, char[]? fileSystemNameBuffer, uint fileSystemNameSize);

        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetDriveType(string rootPathName);

        [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

        [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int SHFileOperation(ref ShFileOpStruct fileOp);

        [DllImport("shell32.dll", EntryPoint = "SHQueryRecycleBinW", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int SHQueryRecycleBin(string rootPath, ref ShQueryRbInfo info);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock ioStatus, nint information, uint length, int infoClass);

        [DllImport("ntdll.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int RtlNtStatusToDosError(int status);
    }
}

/// <summary>The file at a path is not the one ArchiveX checked (its file id differs): nothing was changed.</summary>
public sealed class FileIdentityException : IOException
{
    public FileIdentityException()
    {
    }

    public FileIdentityException(string message)
        : base(message)
    {
    }

    public FileIdentityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
