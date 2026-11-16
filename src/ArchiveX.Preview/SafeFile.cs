using ArchiveX.Application.Preview;

namespace ArchiveX.Preview;

/// <summary>
/// The only way preview code opens files: read-only, sharing read/write/delete so ArchiveX never stops another
/// program from saving, renaming or deleting a file that happens to be previewed.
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

    /// <summary>Throws <see cref="PreviewException"/> (ChangedDuringRead) when the file no longer matches the resolved source.</summary>
    public static void EnsureUnchanged(PreviewSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        FileInfo info;
        try
        {
            info = new FileInfo(source.Path);
            info.Refresh();
        }
        catch (Exception ex) when (IsIo(ex))
        {
            throw Unreadable(ex);
        }

        if (!info.Exists)
        {
            throw new PreviewException(PreviewFailure.Unreadable, "The file disappeared while it was being read.");
        }

        if (info.Length != source.Length || Truncate(info.LastWriteTimeUtc) != source.LastWriteUtc)
        {
            throw new PreviewException(PreviewFailure.ChangedDuringRead, "The file changed while it was being read.");
        }
    }

    public static DateTimeOffset Truncate(DateTime utc) =>
        DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds());

    public static bool IsIo(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    public static PreviewException Unreadable(Exception ex) =>
        new(PreviewFailure.Unreadable, ex.Message, ex);
}
