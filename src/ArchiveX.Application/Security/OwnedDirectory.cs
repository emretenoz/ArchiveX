using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Application.Security;

/// <summary>
/// A folder ArchiveX owns (vault <c>staging/</c>, <c>blobs/ab/cd/</c>, <c>quarantine/</c>, the thumbnail cache, "open with"
/// copies, database backups, preserved databases), opened so that writes and deletes cannot be redirected outside it.
/// <para>
/// The <b>anchor</b> is the root the user or ArchiveX chose (data folder or vault folder). It may itself be a junction —
/// the user's decision. Every folder <i>below</i> the anchor must be a real directory: a junction, symbolic link, mount
/// point or any other reparse point is refused (<see cref="UnsafePathException"/>), never followed.
/// </para>
/// <para>
/// Time-of-check/time-of-use: each folder of the chain is opened by handle with <c>FILE_LIST_DIRECTORY</c> and without
/// <c>FILE_SHARE_DELETE</c>, so while this object lives none of them can be renamed, deleted or replaced by a link. Files are
/// deleted and renamed through their own handle (opened with <c>FILE_FLAG_OPEN_REPARSE_POINT</c>, parent re-checked by final
/// path), not by a second path lookup.
/// </para>
/// </summary>
public sealed class OwnedDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _chain;
    private readonly SafeFileHandle _leaf;

    private OwnedDirectory(string path, string finalPath, List<SafeFileHandle> chain)
    {
        FullPath = path;
        FinalPath = finalPath;
        _chain = chain;
        _leaf = chain[^1];
    }

    /// <summary>The folder as ArchiveX spells it.</summary>
    public string FullPath { get; }

    /// <summary>The folder as Windows resolved it when it was opened.</summary>
    public string FinalPath { get; }

    /// <summary>
    /// Opens <paramref name="anchor"/>\<paramref name="relative"/>, creating missing folders when <paramref name="create"/> is set.
    /// Each component of <paramref name="relative"/> must be a plain name (<see cref="PathPolicy.IsSafeName"/>).
    /// </summary>
    /// <exception cref="UnsafePathException">A folder below the anchor is a reparse point, or a name is unsafe.</exception>
    /// <exception cref="DirectoryNotFoundException">A folder is missing and <paramref name="create"/> is false.</exception>
    public static OwnedDirectory Open(string anchor, string? relative = null, bool create = true)
    {
        var anchorPath = PathPolicy.Require(anchor, "ArchiveX folder");
        var components = string.IsNullOrEmpty(relative)
            ? []
            : relative.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var component in components)
        {
            if (!PathPolicy.IsSafeName(component))
            {
                throw new UnsafePathException($"'{component}' is not a valid folder name.", PathProblem.InvalidCharacter);
            }
        }

        var chain = new List<SafeFileHandle>(components.Length + 1);
        try
        {
            chain.Add(OpenOrCreate(anchorPath, followLink: true, create));
            var anchorFinal = SafeFileSystem.FinalPath(chain[0]);
            var current = anchorPath;
            foreach (var component in components)
            {
                current = Path.Combine(current, component);
                chain.Add(OpenOrCreate(current, followLink: false, create));
            }

            var final = SafeFileSystem.FinalPath(chain[^1]);
            if (!PathPolicy.IsWithin(anchorFinal, final))
            {
                throw new UnsafePathException($"'{current}' resolves to '{final}', outside '{anchorFinal}'.");
            }

            return new OwnedDirectory(current, final, chain);
        }
        catch
        {
            foreach (var handle in chain)
            {
                handle.Dispose();
            }

            throw;
        }
    }

    /// <summary>Full path of <paramref name="name"/> inside this folder (the name must be a plain file name).</summary>
    public string PathOf(string name)
    {
        if (!PathPolicy.IsSafeName(name))
        {
            throw new UnsafePathException($"'{name}' is not a valid file name.", PathProblem.InvalidCharacter);
        }

        return Path.Combine(FullPath, name);
    }

    /// <summary>Creates a new file (never opens or follows an existing entry of that name).</summary>
    public FileStream CreateNew(string name, FileAccess access = FileAccess.Write, FileOptions options = FileOptions.None, int bufferSize = 4096, long preallocationSize = 0) =>
        new(PathOf(name), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = access,
            Share = FileShare.None,
            Options = options,
            BufferSize = bufferSize,
            PreallocationSize = preallocationSize,
        });

    /// <summary>True when a file (not a folder) of that name exists here.</summary>
    public bool FileExists(string name) => File.Exists(PathOf(name));

    /// <summary>Names of the regular files here matching <paramref name="pattern"/> (links and other reparse points skipped).</summary>
    public IEnumerable<string> EnumerateFiles(string pattern = "*") =>
        Directory.EnumerateFiles(FullPath, pattern, new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
            .Select(f => Path.GetFileName(f));

    /// <summary>Names of the real sub-folders here (junctions, symbolic links and mount points skipped).</summary>
    public IEnumerable<string> EnumerateDirectories(string pattern = "*") =>
        Directory.EnumerateDirectories(FullPath, pattern, new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
            .Select(f => Path.GetFileName(f));

    /// <summary>
    /// Deletes the file <paramref name="name"/> in this folder through its own handle (read-only attribute ignored). A link of
    /// that name is removed as a link — its target is never touched. Returns false when nothing of that name exists.
    /// </summary>
    /// <exception cref="UnsafePathException">The entry is a folder, or Windows resolves it outside this folder.</exception>
    public bool DeleteFile(string name)
    {
        var path = PathOf(name);
        using var handle = NativeMethods.CreateFile(SafeFileSystem.ExtendedPath(path),
            NativeMethods.Delete | NativeMethods.FileReadAttributes | NativeMethods.FileWriteAttributes,
            NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
            NativeMethods.FlagOpenReparsePoint | NativeMethods.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound)
            {
                return false;
            }

            throw SafeFileSystem.ToException(error, path);
        }

        var info = SafeFileSystem.Attributes(handle, path);
        if ((info.FileAttributes & NativeMethods.AttributeDirectory) != 0)
        {
            throw new UnsafePathException($"'{path}' is a folder, not a file.");
        }

        EnsureParentIsThis(handle, path);
        MarkForDeletion(handle, path, info.FileAttributes);
        return true;
    }

    /// <summary>
    /// Removes the empty real sub-folder <paramref name="name"/>. A link of that name, or a folder that is not empty, is left
    /// alone and false is returned.
    /// </summary>
    public bool DeleteEmptyDirectory(string name)
    {
        var path = PathOf(name);
        using var handle = NativeMethods.CreateFile(SafeFileSystem.ExtendedPath(path),
            NativeMethods.Delete | NativeMethods.FileReadAttributes | NativeMethods.FileWriteAttributes,
            NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
            NativeMethods.FlagOpenReparsePoint | NativeMethods.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            return false;
        }

        var info = SafeFileSystem.Attributes(handle, path);
        if ((info.FileAttributes & NativeMethods.AttributeDirectory) == 0 || (info.FileAttributes & NativeMethods.AttributeReparsePoint) != 0)
        {
            return false;
        }

        EnsureParentIsThis(handle, path);
        try
        {
            MarkForDeletion(handle, path, info.FileAttributes);
            return true;
        }
        catch (IOException)
        {
            return false; // not empty
        }
    }

    /// <summary>
    /// Renames the regular file <paramref name="name"/> of this folder to <paramref name="destinationName"/> in
    /// <paramref name="destination"/> (same volume), through the file's handle. The source must not be a link. With
    /// <paramref name="replace"/> false an existing destination is never overwritten (<see cref="IOException"/>).
    /// </summary>
    public void MoveFile(string name, OwnedDirectory destination, string destinationName, bool replace)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var path = PathOf(name);
        var target = destination.PathOf(destinationName);
        using var handle = NativeMethods.CreateFile(SafeFileSystem.ExtendedPath(path),
            NativeMethods.Delete | NativeMethods.FileReadAttributes | NativeMethods.Synchronize,
            NativeMethods.ShareRead | NativeMethods.ShareWrite | NativeMethods.ShareDelete, 0, NativeMethods.OpenExisting,
            NativeMethods.FlagOpenReparsePoint | NativeMethods.FlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            throw SafeFileSystem.ToException(Marshal.GetLastPInvokeError(), path);
        }

        var info = SafeFileSystem.Attributes(handle, path);
        if ((info.FileAttributes & (NativeMethods.AttributeDirectory | NativeMethods.AttributeReparsePoint)) != 0)
        {
            throw new UnsafePathException($"'{path}' is a folder or a link and is not moved.");
        }

        EnsureParentIsThis(handle, path);
        Rename(handle, SafeFileSystem.NtPath(target), replace, path, target);
    }

    public void Dispose()
    {
        for (var i = _chain.Count - 1; i >= 0; i--)
        {
            _chain[i].Dispose();
        }
    }

    /// <summary>
    /// Opens the folder; when it is missing and <paramref name="create"/> is set, creates it and opens it again. The parent is
    /// already pinned, so creation makes exactly one real folder — or finds what someone else put there, which the reparse
    /// check in <see cref="OpenDirectory"/> then judges. Opening first keeps the common case to one system call.
    /// </summary>
    private static SafeFileHandle OpenOrCreate(string path, bool followLink, bool create)
    {
        try
        {
            return OpenDirectory(path, followLink);
        }
        catch (Exception ex) when (create && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Directory.CreateDirectory(path);
            return OpenDirectory(path, followLink);
        }
    }

    private static SafeFileHandle OpenDirectory(string path, bool followLink)
    {
        var flags = NativeMethods.FlagBackupSemantics | (followLink ? 0 : NativeMethods.FlagOpenReparsePoint);
        var handle = NativeMethods.CreateFile(SafeFileSystem.ExtendedPath(path),
            NativeMethods.FileListDirectory | NativeMethods.FileReadAttributes | NativeMethods.FileTraverse | NativeMethods.Synchronize,
            NativeMethods.ShareRead | NativeMethods.ShareWrite, 0, NativeMethods.OpenExisting, flags, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw SafeFileSystem.ToException(error, path);
        }

        try
        {
            var info = SafeFileSystem.Attributes(handle, path);
            if ((info.FileAttributes & NativeMethods.AttributeDirectory) == 0)
            {
                throw new UnsafePathException($"'{path}' is a file, not a folder.");
            }

            if (!followLink && (info.FileAttributes & NativeMethods.AttributeReparsePoint) != 0)
            {
                throw new UnsafePathException(
                    $"'{path}' is a junction, symbolic link or other reparse point. ArchiveX does not write through links inside its own folders.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void EnsureParentIsThis(SafeFileHandle handle, string path)
    {
        var final = SafeFileSystem.FinalPath(handle);
        var parent = Path.GetDirectoryName(final);
        if (parent is null || !string.Equals(Domain.Library.PathKey.From(parent), Domain.Library.PathKey.From(FinalPath), StringComparison.Ordinal))
        {
            throw new UnsafePathException($"'{path}' resolves to '{final}', outside '{FinalPath}'.");
        }
    }

    private static void MarkForDeletion(SafeFileHandle handle, string path, uint attributes)
    {
        var flags = NativeMethods.DispositionDelete | NativeMethods.DispositionPosixSemantics | NativeMethods.DispositionIgnoreReadOnly;
        if (NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileDispositionInfoExClass, ref flags, sizeof(uint)))
        {
            return;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error is not (NativeMethods.ErrorInvalidParameter or NativeMethods.ErrorNotSupported or NativeMethods.ErrorInvalidFunction))
        {
            throw SafeFileSystem.ToException(error, path);
        }

        // File systems without FileDispositionInfoEx (FAT, some network servers): clear read-only by handle, then delete.
        if ((attributes & NativeMethods.AttributeReadOnly) != 0)
        {
            var basic = new NativeMethods.FileBasicInfo { FileAttributes = attributes & ~NativeMethods.AttributeReadOnly };
            if (basic.FileAttributes == 0)
            {
                basic.FileAttributes = 0x80; // FILE_ATTRIBUTE_NORMAL
            }

            if (!NativeMethods.SetFileBasicInfo(handle, NativeMethods.FileBasicInfoClass, ref basic, Marshal.SizeOf<NativeMethods.FileBasicInfo>()))
            {
                throw SafeFileSystem.ToException(Marshal.GetLastPInvokeError(), path);
            }
        }

        byte delete = 1;
        if (!NativeMethods.SetFileDisposition(handle, NativeMethods.FileDispositionInfoClass, ref delete, 1))
        {
            throw SafeFileSystem.ToException(Marshal.GetLastPInvokeError(), path);
        }
    }

    private static void Rename(SafeFileHandle handle, string ntTarget, bool replace, string source, string target)
    {
        // FILE_RENAME_INFORMATION: { BOOLEAN ReplaceIfExists (padded); HANDLE RootDirectory; ULONG FileNameLength; WCHAR FileName[] }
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

            Marshal.WriteByte(buffer, 0, replace ? (byte)1 : (byte)0);
            Marshal.WriteIntPtr(buffer, IntPtr.Size, IntPtr.Zero);
            Marshal.WriteInt32(buffer, IntPtr.Size * 2, name.Length);
            Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
            var status = NativeMethods.NtSetInformationFile(handle, out _, buffer, (uint)size, NativeMethods.FileRenameInformationClass);
            if (status < 0)
            {
                var error = NativeMethods.RtlNtStatusToDosError(status);
                throw error switch
                {
                    183 or 80 => new IOException($"'{target}' already exists.", unchecked((int)(0x8007_0000 | (uint)error))),
                    _ => SafeFileSystem.ToException(error, source),
                };
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
