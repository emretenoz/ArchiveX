using ArchiveX.Application.Abstractions;

namespace ArchiveX.Infrastructure.Paths;

/// <summary>
/// Resolves application data locations. Default root: %LOCALAPPDATA%\ArchiveX.
/// The <see cref="DataDirectoryOverrideVariable"/> environment variable redirects all
/// application data, which keeps tests and experiments away from real user data.
/// </summary>
public sealed class AppPaths : IAppPaths
{
    public const string DataDirectoryOverrideVariable = "ARCHIVEX_DATA_DIR";

    public AppPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        LogsDirectory = Path.Combine(Root, "logs");
        SettingsFile = Path.Combine(Root, "settings.json");
        DatabaseFile = Path.Combine(Root, "library", "archivex.db");
        DatabaseBackupsDirectory = Path.Combine(Root, "library", "backups");
        DefaultVaultDirectory = Path.Combine(Root, "vault");
        CacheDirectory = Path.Combine(Root, "cache");
    }

    public string CacheDirectory { get; }

    public string DefaultVaultDirectory { get; }

    public string DatabaseFile { get; }

    public string DatabaseBackupsDirectory { get; }

    public string Root { get; }

    public string LogsDirectory { get; }

    public string SettingsFile { get; }

    public static AppPaths FromEnvironment()
    {
        var overrideRoot = Environment.GetEnvironmentVariable(DataDirectoryOverrideVariable);
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            // Phase 9: an unusable override fails loudly (UnsafePathException) instead of silently using the real profile.
            return new AppPaths(Application.Security.PathPolicy.Require(overrideRoot, DataDirectoryOverrideVariable + " folder"));
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new AppPaths(Path.Combine(localAppData, "ArchiveX"));
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabaseFile)!);
        Directory.CreateDirectory(DatabaseBackupsDirectory);
    }
}
