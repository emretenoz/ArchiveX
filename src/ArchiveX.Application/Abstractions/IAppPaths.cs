namespace ArchiveX.Application.Abstractions;

/// <summary>Well-known locations for application-owned data. Never points at user content.</summary>
public interface IAppPaths
{
    /// <summary>Absolute root of all ArchiveX application data.</summary>
    string Root { get; }

    /// <summary>Directory for structured log files.</summary>
    string LogsDirectory { get; }

    /// <summary>Path of the user preferences file.</summary>
    string SettingsFile { get; }

    /// <summary>Path of the library catalog database (SQLite).</summary>
    string DatabaseFile { get; }

    /// <summary>Directory for automatic database backups (for example before migrations).</summary>
    string DatabaseBackupsDirectory { get; }

    /// <summary>Default managed vault location, used until the user chooses another one.</summary>
    string DefaultVaultDirectory { get; }

    /// <summary>Directory for disposable derived data (thumbnail cache, temporary copies). Never holds originals.</summary>
    string CacheDirectory { get; }

    /// <summary>Creates the application directories if they do not exist.</summary>
    void EnsureDirectories();
}
