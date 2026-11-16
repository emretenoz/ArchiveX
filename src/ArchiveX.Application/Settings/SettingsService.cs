using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Settings;

public sealed class SettingsService : ISettingsService, IDisposable
{
    private readonly ISettingsStore _store;
    private readonly ILogger<SettingsService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppSettings _current;

    public SettingsService(ISettingsStore store, ILogger<SettingsService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _logger = logger;
        _current = store.Load();
    }

    public AppSettings Current => Volatile.Read(ref _current);

    public event EventHandler<AppSettings>? Changed;

    public async Task UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        AppSettings next;
        try
        {
            next = update(Current) ?? throw new InvalidOperationException("Settings update returned null.");
            if (next == Current)
            {
                return;
            }

            // Persist first: in-memory state only changes once the new value is durable.
            await _store.SaveAsync(next, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _current, next);
            _logger.LogInformation("Settings updated: Theme={Theme}, Language={Language}", next.Theme, next.Language);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(this, next);
    }

    public void Dispose() => _gate.Dispose();
}
