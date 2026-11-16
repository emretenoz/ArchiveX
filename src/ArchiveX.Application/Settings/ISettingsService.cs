namespace ArchiveX.Application.Settings;

/// <summary>Holds the current settings and coordinates persisted updates.</summary>
public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>Raised after a change has been persisted. May be raised on a background thread.</summary>
    event EventHandler<AppSettings>? Changed;

    /// <summary>
    /// Applies <paramref name="update"/> and persists the result. If persisting fails,
    /// <see cref="Current"/> is left unchanged and the exception propagates.
    /// </summary>
    Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default);
}
