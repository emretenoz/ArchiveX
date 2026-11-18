using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using Microsoft.Win32.SafeHandles;

namespace ArchiveX.Preview;

/// <summary>
/// The only way preview code opens files: read-only, sharing read/write/delete so ArchiveX never stops another
/// program from saving, renaming or deleting a file that happens to be previewed. Inside the decoder worker (Phase 13.1)
/// a source carries an already open handle and no path is ever opened.
/// </summary>
internal static class SafeFile
{
    public static FileStream OpenRead(string path, bool sequential = true) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | (sequential ? FileOptions.SequentialScan : FileOptions.RandomAccess),
            BufferSize = 0, // callers buffer themselves; WinRT adapters seek a lot
        });

    /// <summary>
    /// Opens the bytes of <paramref name="source"/>: through its handle when it has one (worker), otherwise by path. Each stream over
    /// a handle has its own position and does not close the shared handle.
    /// </summary>
    public static FileStream OpenRead(PreviewSource source, bool sequential = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.FileHandle is not { } handle)
        {
            return OpenRead(source.Path, sequential);
        }

        if (handle.IsClosed || handle.IsInvalid)
        {
            throw new PreviewException(PreviewFailure.Unreadable, "The file handle is no longer valid.");
        }

        return new FileStream(new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false), FileAccess.Read, bufferSize: 0);
    }

    /// <summary>Throws <see cref="PreviewException"/> (ChangedDuringRead) when the file no longer matches the resolved source.</summary>
    public static void EnsureUnchanged(PreviewSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        long length;
        DateTime written;
        try
        {
            if (source.FileHandle is { } handle)
            {
                // Worker: the handle names the very file that was read; its current size and time must still be the resolved ones.
                length = RandomAccess.GetLength(handle);
                written = File.GetLastWriteTimeUtc(handle);
            }
            else
            {
                var info = new FileInfo(source.Path);
                info.Refresh();
                if (!info.Exists)
                {
                    throw new PreviewException(PreviewFailure.Unreadable, "The file disappeared while it was being read.");
                }

                length = info.Length;
                written = info.LastWriteTimeUtc;
            }
        }
        catch (Exception ex) when (IsIo(ex))
        {
            throw Unreadable(ex);
        }

        if (length != source.Length || Truncate(written) != source.LastWriteUtc)
        {
            throw new PreviewException(PreviewFailure.ChangedDuringRead, "The file changed while it was being read.");
        }
    }

    /// <summary>
    /// Worker, before a path-based shell call (thumbnails, property handlers): the path must still name the file the handle was
    /// opened on. Narrows the window in which the file could be replaced between ArchiveX's checks and the shell's own open.
    /// </summary>
    public static void EnsurePathMatchesHandle(PreviewSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.FileHandle is not { } handle)
        {
            return;
        }

        string? byPath, byHandle;
        try
        {
            byPath = SafeFileSystem.TryGetFinalPath(source.Path);
            byHandle = SafeFileSystem.FinalPathOf(handle);
        }
        catch (Exception ex) when (IsIo(ex))
        {
            throw Unreadable(ex);
        }

        if (byPath is null || !string.Equals(byPath, byHandle, StringComparison.OrdinalIgnoreCase))
        {
            throw new PreviewException(PreviewFailure.ChangedDuringRead, "The path no longer names the file that was opened.");
        }
    }

    public static DateTimeOffset Truncate(DateTime utc) =>
        DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds());

    public static bool IsIo(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    public static PreviewException Unreadable(Exception ex) =>
        new(PreviewFailure.Unreadable, ex.Message, ex);
}
