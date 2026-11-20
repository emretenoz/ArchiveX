using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Indexing.Scanning;

/// <summary>One entry of a directory listing (name, attributes, size, write time and — Phase 15 — the file ID).</summary>
internal readonly record struct DirectoryEntry(string Name, FileAttributes Attributes, long Size, DateTime LastWriteUtc, long FileId)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;

    public bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
}

/// <summary>
/// Lists one directory with <c>GetFileInformationByHandleEx(FileIdBothDirectoryInfo)</c> (Phase 15, ADR-110): the same metadata the
/// .NET enumerator returns, plus each entry's 64-bit file ID, from one directory handle opened for listing only — no file is opened,
/// so cloud placeholders are never recalled. When a file system or server does not support this information class the caller falls
/// back to the .NET enumerator (no file IDs). Errors surface as the usual .NET exceptions (HRESULT kept), so the scanner can tell
/// "this folder" from "the drive went away".
/// </summary>
internal static class DirectoryLister
{
    private const uint FileListDirectory = 0x0001;
    private const uint Synchronize = 0x0010_0000;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FlagBackupSemantics = 0x0200_0000;
    private const int FileIdBothDirectoryInfo = 10;
    private const int BufferSize = 64 * 1024;

    private const int ErrorNoMoreFiles = 18;
    private const int ErrorInvalidFunction = 1;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInvalidLevel = 124;

    // FILE_ID_BOTH_DIR_INFO field offsets.
    private const int NextEntryOffset = 0;
    private const int LastWriteTimeOffset = 24;
    private const int EndOfFileOffset = 40;
    private const int FileAttributesOffset = 56;
    private const int FileNameLengthOffset = 60;
    private const int FileIdOffset = 96;
    private const int FileNameOffset = 104;

    /// <summary>Lists <paramref name="directory"/> into <paramref name="entries"/>. False: not supported here (use the fallback).</summary>
    public static bool TryList(string directory, List<DirectoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        using var handle = CreateFile(ExtendedPath(Path.GetFullPath(directory)), FileListDirectory | Synchronize, ShareAll, 0, OpenExisting,
            FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            throw ToException(Marshal.GetLastPInvokeError(), directory);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var first = true;
            while (true)
            {
                if (!GetFileInformationByHandleEx(handle, FileIdBothDirectoryInfo, buffer, BufferSize))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == ErrorNoMoreFiles)
                    {
                        return true;
                    }

                    if (first && error is ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidLevel or ErrorInvalidFunction)
                    {
                        return false;
                    }

                    throw ToException(error, directory);
                }

                first = false;
                Parse(buffer.AsSpan(0, BufferSize), entries);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void Parse(ReadOnlySpan<byte> buffer, List<DirectoryEntry> entries)
    {
        var offset = 0;
        while (true)
        {
            var entry = buffer[offset..];
            var next = BinaryPrimitives.ReadInt32LittleEndian(entry[NextEntryOffset..]);
            var nameBytes = BinaryPrimitives.ReadInt32LittleEndian(entry[FileNameLengthOffset..]);
            if (nameBytes < 0 || FileNameOffset + nameBytes > entry.Length)
            {
                throw new IOException("The directory listing returned by Windows is malformed.");
            }

            var name = Encoding.Unicode.GetString(entry.Slice(FileNameOffset, nameBytes));
            if (name is not ("." or ".."))
            {
                var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[FileAttributesOffset..]);
                var writeTime = BinaryPrimitives.ReadInt64LittleEndian(entry[LastWriteTimeOffset..]);
                entries.Add(new DirectoryEntry(
                    name,
                    attributes,
                    BinaryPrimitives.ReadInt64LittleEndian(entry[EndOfFileOffset..]),
                    writeTime <= 0 ? DateTime.FromFileTimeUtc(0) : DateTime.FromFileTimeUtc(writeTime),
                    BinaryPrimitives.ReadInt64LittleEndian(entry[FileIdOffset..])));
            }

            if (next <= 0 || offset + next >= buffer.Length)
            {
                return;
            }

            offset += next;
        }
    }

    private static string ExtendedPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    private static Exception ToException(int error, string path) => error switch
    {
        2 => new FileNotFoundException($"'{path}' was not found.", path),
        3 => new DirectoryNotFoundException($"A folder in '{path}' was not found."),
        5 => new UnauthorizedAccessException($"Access to '{path}' is denied."),
        _ => new IOException($"'{path}': {new Win32Exception(error).Message}", unchecked((int)(0x8007_0000 | (uint)error))),
    };

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, [Out] byte[] buffer, int bufferSize);
}
