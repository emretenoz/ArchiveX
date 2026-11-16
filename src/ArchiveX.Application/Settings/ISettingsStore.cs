namespace ArchiveX.Application.Settings;

/// <summary>Persistence for <see cref="AppSettings"/>.</summary>
public interface ISettingsStore
{
    /// <summary>
    /// Loads settings. Returns defaults when no file exists. A corrupt file is preserved
    /// (never silently overwritten) and the last good backup or defaults are returned.
    /// Synchronous because it runs once at startup, before the UI exists, on a tiny file.
    /// </summary>
    AppSettings Load();

    /// <summary>Persists settings atomically (write to temp file, then replace).</summary>
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
