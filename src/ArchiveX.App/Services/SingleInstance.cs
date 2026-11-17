using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ArchiveX.Application.Security;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Paths;

namespace ArchiveX.App.Services;

/// <summary>
/// Keeps a second ArchiveX process away from a data folder that is already in use (<see cref="DataFolderLock"/>). The second
/// process asks the first to show its window and exits before it creates a log file, opens the database or runs any start-up
/// recovery. Instances that use different data folders (<c>ARCHIVEX_DATA_DIR</c>) do not see each other.
/// </summary>
internal static class SingleInstance
{
    private const int AsfwAny = -1;

    private static DataFolderLock? _lock;
    private static EventWaitHandle? _activate;
    private static RegisteredWaitHandle? _registration;

    /// <summary>Raised on a thread-pool thread when another launch asked this instance to come forward.</summary>
    public static event EventHandler? ActivationRequested;

    /// <summary>
    /// Returns when this process owns the data folder. Otherwise signals the owner and ends this process with exit code 0.
    /// </summary>
    /// <exception cref="UnsafePathException">The lock file name is taken by a folder or a link.</exception>
    public static void EnsureFirstOrExit(AppPaths paths)
    {
        var name = @"Local\ArchiveX.Activate." + Key(paths);
        _lock = DataFolderLock.TryAcquire(paths);
        if (_lock is null)
        {
            SignalOwner(name);
            Environment.Exit(0);
        }

        try
        {
            _activate = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            _registration = ThreadPool.RegisterWaitForSingleObject(_activate, static (_, _) => ActivationRequested?.Invoke(null, EventArgs.Empty), null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // Bringing the first window forward is a convenience; the lock above is what protects the data.
            _activate = null;
        }
    }

    /// <summary>Brings <paramref name="hwnd"/> to the foreground (restoring it when minimized). Call on the UI thread.</summary>
    public static void BringToFront(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, 9 /* SW_RESTORE */);
        }

        SetForegroundWindow(hwnd);
    }

    private static void SignalOwner(string name)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(name, out var owner))
            {
                using (owner)
                {
                    AllowSetForegroundWindow(AsfwAny); // this process was just started by the user, so it may hand the foreground on
                    owner.Set();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // The owner keeps running either way; this process still exits.
        }
    }

    /// <summary>Stable, name-safe key of the data folder (as Windows resolves it, so aliases of one folder share a key).</summary>
    private static string Key(AppPaths paths)
    {
        var resolved = SafeFileSystem.TryGetFinalPath(paths.Root) ?? paths.Root;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PathKey.From(resolved))), 0, 16);
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int command);
}
