using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Security;

namespace ArchiveX.Infrastructure.Paths;

/// <summary>
/// One ArchiveX process per data folder. Start-up treats what it finds as left by a session that has ended: jobs still marked
/// running are reconciled as interrupted (and automatic ones re-queued), unfinished imports are closed and their staging files
/// removed, and a session marker is taken as an unclean shutdown. All of that is wrong — and two scans of one folder can mark
/// existing files missing — when the "previous" session is in fact another live process. The lock is a file in the data
/// folder held open without sharing for the lifetime of the process, so it follows the folder itself (however it is spelled:
/// junction, <c>subst</c> drive, 8.3 name) and Windows releases it when the process ends, however it ends.
/// </summary>
public sealed class DataFolderLock : IDisposable
{
    public const string FileName = "archivex.lock";

    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private readonly FileStream _stream;

    private DataFolderLock(FileStream stream) => _stream = stream;

    /// <summary>
    /// Takes the lock, or returns null when another process holds it. Nothing is ever written to or deleted through the lock
    /// file; an entry of that name that is a folder or a link is refused instead of being opened.
    /// </summary>
    /// <exception cref="UnsafePathException">The lock name is taken by a folder, a link or another reparse point.</exception>
    public static DataFolderLock? TryAcquire(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var root = Path.GetFullPath(paths.Root);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, FileName);
        var entry = SafeFileSystem.Inspect(path);
        if (entry.Exists && (entry.IsDirectory || entry.IsReparsePoint))
        {
            throw new UnsafePathException($"'{path}' must be an ordinary file; ArchiveX uses it to make sure only one copy of the app works in this data folder.");
        }

        try
        {
            return new DataFolderLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
        {
            return null;
        }
    }

    public void Dispose() => _stream.Dispose();
}
