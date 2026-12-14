using ArchiveX.Application.Automation;

namespace ArchiveX.Infrastructure.Storage;

/// <summary>
/// <see cref="IDirectoryWatcherFactory"/> over <see cref="FileSystemWatcher"/> (Phase 14, ADR-118). The watcher only reports that
/// something changed below a folder; it never reports which file, and nothing it reports is stored. A buffer overflow
/// (<see cref="InternalBufferOverflowException"/>) is reported as <see cref="WatcherSignal.Overflow"/>, any other watcher error as
/// <see cref="WatcherSignal.Error"/>: in both cases the folder is scanned.
/// </summary>
public sealed class FileSystemDirectoryWatcherFactory : IDirectoryWatcherFactory
{
    /// <summary>64 KiB: the largest buffer Windows guarantees for network paths; overflow still falls back to a scan.</summary>
    public const int DefaultBufferSize = 64 * 1024;

    public FileSystemDirectoryWatcherFactory()
        : this(DefaultBufferSize)
    {
    }

    /// <param name="bufferSize">Kernel buffer per watcher (tests use the 4 KiB minimum to provoke an overflow).</param>
    public FileSystemDirectoryWatcherFactory(int bufferSize)
    {
        BufferSize = Math.Clamp(bufferSize, 4096, DefaultBufferSize);
    }

    public int BufferSize { get; }

    public IDirectoryWatcher Watch(string path, Action<WatcherSignal> signal, Func<string, bool>? ignore = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(signal);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException("The folder to watch does not exist.");
        }

        var watcher = new FileSystemWatcher(path)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = BufferSize,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        // ADR-165: a change below an excluded folder (ArchiveX's own database among them) is not a reason to scan. The path is only
        // compared; it is never stored.
        bool Ignored(string changed) => ignore?.Invoke(changed) == true;
        void Changed(object? sender, FileSystemEventArgs e)
        {
            if (!Ignored(e.FullPath))
            {
                signal(WatcherSignal.Changed);
            }
        }

        watcher.Created += Changed;
        watcher.Changed += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += (_, e) =>
        {
            if (!Ignored(e.FullPath) || !Ignored(e.OldFullPath))
            {
                signal(WatcherSignal.Changed);
            }
        };
        watcher.Error += (_, e) => signal(e.GetException() is InternalBufferOverflowException ? WatcherSignal.Overflow : WatcherSignal.Error);
        try
        {
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            watcher.Dispose();
            throw;
        }

        return new Handle(watcher);
    }

    private sealed class Handle(FileSystemWatcher watcher) : IDirectoryWatcher
    {
        public void Dispose()
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
    }
}
