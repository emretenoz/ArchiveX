using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Application.Security;

/// <summary>What a path is on disk right now, read by handle without following links or recalling cloud files.</summary>
public readonly record struct FileSystemEntryInfo(bool Exists, bool IsDirectory, bool IsReparsePoint, uint ReparseTag)
{
    public const uint TagMountPoint = 0xA000_0003; // junctions and volume mount points
    public const uint TagSymlink = 0xA000_000C;

    /// <summary>A junction, mount point or symbolic link: something that redirects to another place.</summary>
    public bool IsLink => IsReparsePoint && ReparseTag is TagMountPoint or TagSymlink;

    /// <summary>A reparse point that is not a link: cloud placeholders, deduplicated files, WIM/WOF files and similar.</summary>
    public bool IsOtherReparsePoint => IsReparsePoint && !IsLink;
}

/// <summary>
/// Handle-based file-system checks (Windows). Opens use <c>FILE_FLAG_OPEN_REPARSE_POINT</c> where the question is about the
/// entry itself, and only <c>FILE_READ_ATTRIBUTES</c>, so a cloud placeholder is never downloaded by a check.
/// </summary>
public static class SafeFileSystem
{
    /// <summary>Attributes and reparse tag of <paramref name="path"/> itself (a link is reported, not followed).</summary>
    public static FileSystemEntryInfo Inspect(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var handle = NativeMethods.CreateFile(ExtendedPath(Path.GetFullPath(path)), NativeMethods.FileReadAttributes,
            NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
            NativeMethods.FlagOpenReparsePoint | NativeMethods.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound)
            {
                return default;
            }

            throw ToException(error, path);
        }

        var info = Attributes(handle, path);
        return new FileSystemEntryInfo(true, (info.FileAttributes & NativeMethods.AttributeDirectory) != 0,
            (info.FileAttributes & NativeMethods.AttributeReparsePoint) != 0, info.ReparseTag);
    }

    /// <summary>
    /// The path Windows resolves <paramref name="path"/> to (links followed, 8.3 names expanded, <c>\\?\</c> removed), or
    /// null when it does not exist or cannot be opened. Opening only reads attributes, so cloud files are not recalled.
    /// </summary>
    public static string? TryGetFinalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            using var handle = NativeMethods.CreateFile(ExtendedPath(Path.GetFullPath(path)), NativeMethods.FileReadAttributes,
                NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
                NativeMethods.FlagBackupSemantics, 0);
            return handle.IsInvalid ? null : FinalPath(handle);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or Win32Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Volume serial and file id (the 16 hex digits a folder listing reports) of what <paramref name="path"/> leads to, or null when
    /// it does not exist, cannot be opened, or its file system has no ids. Two spellings of one folder give the same pair.
    /// </summary>
    public static (uint Serial, string FileId)? TryGetFileIdentity(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            using var handle = NativeMethods.CreateFile(ExtendedPath(Path.GetFullPath(path)), NativeMethods.FileReadAttributes,
                NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
                NativeMethods.FlagBackupSemantics, 0);
            if (handle.IsInvalid || !NativeMethods.GetFileInformationByHandle(handle, out var info))
            {
                return null;
            }

            var id = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return id == 0 ? null : (info.VolumeSerialNumber, id.ToString("X16", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the two locations overlap, either as written or after Windows resolves them (junctions, symbolic links,
    /// <c>subst</c> drives and 8.3 short names can make two different spellings name the same folder).
    /// </summary>
    public static bool OverlapsResolved(string a, string b)
    {
        if (PathPolicy.Overlaps(a, b))
        {
            return true;
        }

        var ra = TryGetFinalPath(a);
        var rb = TryGetFinalPath(b);
        return ra is not null && rb is not null && PathPolicy.Overlaps(ra, rb);
    }

    /// <summary>True when <paramref name="candidate"/> lies inside <paramref name="root"/> as written or after resolution.</summary>
    public static bool IsWithinResolved(string root, string candidate)
    {
        if (PathPolicy.IsWithin(root, candidate))
        {
            return true;
        }

        var rr = TryGetFinalPath(root);
        var rc = TryGetFinalPath(candidate);
        return rr is not null && rc is not null && PathPolicy.IsWithin(rr, rc);
    }

    /// <summary>
    /// Phase 13.1: opens an existing regular file for reading, for a decoder worker process. The file itself is opened
    /// (<c>FILE_FLAG_OPEN_REPARSE_POINT</c>), so a link or junction swapped in after earlier checks is not followed: the open handle
    /// is checked and refused when it is a directory, a reparse point (links, cloud placeholders) or — unless
    /// <paramref name="allowRecall"/> (the user agreed to download it) — a file whose data is not on this PC. Synchronous, shared
    /// read/write/delete (another program can still save or delete the file); the caller owns the handle.
    /// </summary>
    public static SafeFileHandle OpenFileForReading(string path, bool allowRecall = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        const uint GenericRead = 0x8000_0000;
        var handle = NativeMethods.CreateFile(ExtendedPath(full), GenericRead,
            NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
            allowRecall ? 0 : NativeMethods.FlagOpenReparsePoint, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw ToException(error, path);
        }

        try
        {
            var info = Attributes(handle, path);
            const uint Offline = 0x1000, RecallOnOpen = 0x4_0000, RecallOnDataAccess = 0x40_0000;
            if ((info.FileAttributes & NativeMethods.AttributeDirectory) != 0
                || (!allowRecall && (info.FileAttributes & (NativeMethods.AttributeReparsePoint | Offline | RecallOnOpen | RecallOnDataAccess)) != 0))
            {
                throw new UnauthorizedAccessException($"'{path}' is not a regular local file (link, placeholder or directory); it is not opened.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>The final path of an open file handle (links resolved, no <c>\\?\</c> prefix).</summary>
    public static string FinalPathOf(SafeFileHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return FinalPath(handle);
    }

    internal static NativeMethods.FileAttributeTagInfo Attributes(SafeFileHandle handle, string pathForErrors)
    {
        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileAttributeTagInfoClass, out var info,
                Marshal.SizeOf<NativeMethods.FileAttributeTagInfo>()))
        {
            throw ToException(Marshal.GetLastPInvokeError(), pathForErrors);
        }

        return info;
    }

    /// <summary>Final path of an open handle without the <c>\\?\</c> / <c>\\?\UNC\</c> prefix.</summary>
    internal static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[512];
        while (true)
        {
            var length = NativeMethods.GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                throw ToException(Marshal.GetLastPInvokeError(), "(handle)");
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

            buffer = new char[length + 1];
        }
    }

    /// <summary>Win32 path with the long-path prefix, so components are taken literally and length is not limited to MAX_PATH.</summary>
    internal static string ExtendedPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }

    /// <summary>NT object-manager form (<c>\??\C:\…</c>, <c>\??\UNC\server\share\…</c>) used by <c>NtSetInformationFile</c> renames.</summary>
    internal static string NtPath(string fullPath)
    {
        var sb = new StringBuilder(@"\??\");
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            sb.Append(@"UNC\").Append(fullPath.AsSpan(2));
        }
        else
        {
            sb.Append(fullPath);
        }

        return sb.ToString();
    }

    internal static Exception ToException(int error, string path) => error switch
    {
        NativeMethods.ErrorFileNotFound => new FileNotFoundException($"'{path}' was not found.", path),
        NativeMethods.ErrorPathNotFound => new DirectoryNotFoundException($"A folder in '{path}' was not found."),
        NativeMethods.ErrorAccessDenied => new UnauthorizedAccessException($"Access to '{path}' is denied."),
        _ => new IOException($"'{path}': {new Win32Exception(error).Message}", unchecked((int)(0x8007_0000 | (uint)error))),
    };
}
