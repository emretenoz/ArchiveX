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

    /// <summary>Creates the application directories if they do not exist.</summary>
    void EnsureDirectories();
}
