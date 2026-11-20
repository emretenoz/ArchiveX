using ArchiveX.Application.Abstractions;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Sources;

/// <summary>
/// Watches registered folders while ArchiveX runs (Phase 15, ADR-108). Bounded work only:
/// <list type="bullet">
/// <item>every 5 s it compares the drive-letter mask (one cheap call, no I/O) — a change makes every local source due at once,
/// which is how a connected, removed or re-lettered drive is noticed;</item>
/// <item>available sources are re-checked every 5 min (network: 2 min); unavailable network shares back off from 30 s to 10 min;
/// unavailable local drives are re-checked when the mask changes and every 10 min;</item>
/// <item>at most <see cref="MaxConcurrentChecks"/> checks run at once, one per source, each bounded by its class timeout.</item>
/// </list>
/// Nothing here polls file contents, mounts anything, or retries forever: every source has one next-due time.
/// </summary>
public sealed class StorageMonitor : IDisposable
{
    public const int MaxConcurrentChecks = 4;

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

    private readonly ISourceService _sources;
    private readonly SourceStorageService _storage;
    private readonly IStorageInspector _inspector;
    private readonly IClock _clock;
    private readonly ILogger<StorageMonitor> _logger;
    private readonly Dictionary<Guid, Schedule> _schedules = [];
    private readonly HashSet<Guid> _running = [];
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _slots = new(MaxConcurrentChecks, MaxConcurrentChecks);
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private uint? _lastMask;

    public StorageMonitor(ISourceService sources, SourceStorageService storage, IStorageInspector inspector, IClock clock, ILogger<StorageMonitor> logger)
    {
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private sealed class Schedule
    {
        public DateTimeOffset Due { get; set; }

        public int Failures { get; set; }

        public StorageClass Class { get; set; }
    }

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(Tick);
            do
            {
                try
                {
                    await TickAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or TimeoutException)
                {
                    _logger.LogWarning(ex, "Storage monitoring tick failed; it runs again shortly");
                }
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }, token);
    }

    /// <summary>Makes a source due now (after a failed operation, or when the user asks).</summary>
    public void RequestCheck(Guid sourceId)
    {
        lock (_gate)
        {
            if (_schedules.TryGetValue(sourceId, out var schedule))
            {
                schedule.Due = DateTimeOffset.MinValue;
            }
        }
    }

    /// <summary>One monitoring pass: finds due sources and checks them (bounded). Public for tests and the "Check all" action.</summary>
    public async Task<int> TickAsync(CancellationToken cancellationToken = default)
    {
        var mask = _inspector.GetDriveMask();
        bool maskChanged;
        lock (_gate)
        {
            maskChanged = _lastMask is { } last && last != mask;
            _lastMask = mask;
        }

        var sources = await _sources.ListSourcesAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.UtcNow;
        var due = new List<Source>();
        lock (_gate)
        {
            var known = new HashSet<Guid>();
            foreach (var source in sources)
            {
                known.Add(source.Id);
                if (source.IsRemoved || !source.IsEnabled || source.RelocatingFrom is not null)
                {
                    continue;
                }

                if (!_schedules.TryGetValue(source.Id, out var schedule))
                {
                    schedule = new Schedule { Due = DateTimeOffset.MinValue, Class = source.StorageClass };
                    _schedules[source.Id] = schedule;
                }

                if (maskChanged && source.StorageClass != StorageClass.Network)
                {
                    schedule.Due = DateTimeOffset.MinValue;
                }

                if (schedule.Due <= now && _running.Add(source.Id))
                {
                    due.Add(source);
                }
            }

            foreach (var gone in _schedules.Keys.Where(id => !known.Contains(id)).ToList())
            {
                _schedules.Remove(gone);
            }
        }

        if (due.Count == 0)
        {
            return 0;
        }

        await Task.WhenAll(due.Select(s => CheckOneAsync(s, cancellationToken))).ConfigureAwait(false);
        return due.Count;
    }

    private async Task CheckOneAsync(Source source, CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SourceState? state = null;
        StorageClass storageClass = source.StorageClass;
        try
        {
            var outcome = await _storage.CheckAsync(source.Id, queueScanOnReconnect: true, cancellationToken).ConfigureAwait(false);
            state = outcome?.Check.State;
            if (outcome?.Check.Facts.Class is { } c and not StorageClass.Unknown)
            {
                storageClass = c;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Data.Common.DbException or TimeoutException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Storage check of source {Id} failed", source.Id);
        }
        finally
        {
            _slots.Release();
            lock (_gate)
            {
                _running.Remove(source.Id);
                if (_schedules.TryGetValue(source.Id, out var schedule))
                {
                    schedule.Class = storageClass;
                    if (state == SourceState.Available)
                    {
                        schedule.Failures = 0;
                        schedule.Due = _clock.UtcNow + StorageTimeouts.HealthInterval(storageClass);
                    }
                    else
                    {
                        schedule.Failures++;
                        schedule.Due = _clock.UtcNow + StorageTimeouts.RetryDelay(storageClass, schedule.Failures);
                    }
                }
            }
        }
    }

    /// <summary>When the source is checked next (tests and diagnostics).</summary>
    public DateTimeOffset? NextCheck(Guid sourceId)
    {
        lock (_gate)
        {
            return _schedules.TryGetValue(sourceId, out var schedule) ? schedule.Due : null;
        }
    }

    public async Task StopAsync()
    {
        if (_stop is null || _loop is null)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            _logger.LogDebug(ex, "Storage monitor stopped");
        }
    }

    public void Dispose()
    {
        _stop?.Cancel();
        _stop?.Dispose();
        _slots.Dispose();
    }
}
