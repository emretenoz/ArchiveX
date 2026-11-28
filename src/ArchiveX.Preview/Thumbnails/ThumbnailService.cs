using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Imaging;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview.Thumbnails;

/// <summary>
/// Lazy thumbnails with a disk cache.
/// <list type="bullet">
/// <item>The cache key covers the content identity (blob hash, or path + size + modification time), the size variant
///   and <see cref="GeneratorVersion"/>, so a changed file never gets an old thumbnail as "current".</item>
/// <item>Requests for the same key share one generation; generation stops only when every requester has cancelled
///   (list rows scrolled off screen cancel their requests).</item>
/// <item>At most <see cref="PreviewLimits.ThumbnailWorkers"/> generations run at once.</item>
/// <item>Failures are cached as small negative entries for that content identity only.</item>
/// <item>When a file cannot be read now, a thumbnail cached for the version the catalog last recorded is returned
///   as <see cref="ThumbnailFreshness.CachedUnverified"/>.</item>
/// </list>
/// </summary>
public sealed class ThumbnailService : IThumbnailService, IDisposable
{
    /// <summary>Bump to invalidate every cached thumbnail (for example after changing how they are made).</summary>
    // 2: Phase 13 (embedded audio covers for every copy); 3: Phase 13.2 (video poster frames for vault copies and where the shell has
    // only an icon). Earlier "not supported" entries are not reused.
    public const int GeneratorVersion = 3;

    private readonly IPreviewSourceResolver _resolver;
    private readonly IFileTypeDetector _detector;
    private readonly IThumbnailProvider[] _providers;
    private readonly IThumbnailCache _cache;
    private readonly PreviewLimits _limits;
    private readonly ILogger<ThumbnailService> _logger;
    private readonly SemaphoreSlim _workers;
    private readonly Dictionary<string, Generation> _inFlight = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private int _storesSinceTrim;
    private int _trimming;

    public ThumbnailService(
        IPreviewSourceResolver resolver,
        IFileTypeDetector detector,
        IEnumerable<IPreviewProvider> providers,
        IThumbnailCache cache,
        PreviewLimits limits,
        ILogger<ThumbnailService> logger)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _providers = providers.OfType<IThumbnailProvider>().ToArray();
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _workers = new SemaphoreSlim(Math.Max(1, limits.ThumbnailWorkers));
    }

    /// <summary>Generations started (for tests and diagnostics).</summary>
    public int GenerationsStarted => Volatile.Read(ref _generationsStarted);

    private int _generationsStarted;

    public static string KeyFor(string contentIdentity, ThumbnailSize size)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentIdentity);
        var text = string.Create(CultureInfo.InvariantCulture, $"v{GeneratorVersion}|{(int)size}|{contentIdentity}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    public async Task<ThumbnailResult> GetAsync(Guid itemId, ThumbnailSize size, CancellationToken cancellationToken = default)
    {
        var resolution = await _resolver.ResolveAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (resolution is not { Status: SourceStatus.Available, Source: { } source })
        {
            return await FromLastKnownAsync(resolution, size, cancellationToken).ConfigureAwait(false);
        }

        var key = KeyFor(source.ContentIdentity, size);
        var cached = await _cache.TryGetAsync(key, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
        {
            return ToResult(cached, ThumbnailFreshness.Current);
        }

        return await JoinAsync(key, source, size, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _workers.Dispose();

    private async Task<ThumbnailResult> FromLastKnownAsync(SourceResolution resolution, ThumbnailSize size, CancellationToken cancellationToken)
    {
        var status = resolution.Status == SourceStatus.OnlineOnly ? ThumbnailStatus.OnlineOnly : ThumbnailStatus.Unavailable;
        if (resolution.LastKnownIdentity is { } identity)
        {
            var cached = await _cache.TryGetAsync(KeyFor(identity, size), cancellationToken).ConfigureAwait(false);
            if (cached is { Kind: ThumbnailEntryKind.Image })
            {
                return ToResult(cached, ThumbnailFreshness.CachedUnverified) with { SourceStatus = resolution.Status };
            }
        }

        return new ThumbnailResult(status) { SourceStatus = resolution.Status };
    }

    /// <summary>Joins (or starts) the single generation for <paramref name="key"/>.</summary>
    private async Task<ThumbnailResult> JoinAsync(string key, PreviewSource source, ThumbnailSize size, CancellationToken cancellationToken)
    {
        Generation generation;
        lock (_lock)
        {
            // A generation whose requesters all left is being cancelled; start a fresh one instead of joining it.
            if (!_inFlight.TryGetValue(key, out generation!) || generation.CancelRequested)
            {
                generation = new Generation();
                _inFlight[key] = generation;
                generation.Task = RunAsync(key, source, size, generation);
            }

            generation.Waiters++;
        }

        try
        {
            return await generation.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (--generation.Waiters == 0 && !generation.Done)
                {
                    generation.CancelRequested = true;
                    generation.Cancellation.Cancel(); // nobody wants it any more
                }
            }

            throw;
        }
    }

    private async Task<ThumbnailResult> RunAsync(string key, PreviewSource source, ThumbnailSize size, Generation generation)
    {
        await Task.Yield();
        var ct = generation.Cancellation.Token;
        try
        {
            await _workers.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // A generation that finished between this request's cache miss and its join already stored the result.
                var cached = await _cache.TryGetAsync(key, ct).ConfigureAwait(false);
                if (cached is not null)
                {
                    return ToResult(cached, ThumbnailFreshness.Current);
                }

                Interlocked.Increment(ref _generationsStarted);
                return await GenerateAsync(key, source, size, ct).ConfigureAwait(false);
            }
            finally
            {
                _workers.Release();
            }
        }
        finally
        {
            lock (_lock)
            {
                if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, generation))
                {
                    _inFlight.Remove(key);
                }

                generation.Done = true;
                generation.Cancellation.Dispose();
            }
        }
    }

    private async Task<ThumbnailResult> GenerateAsync(string key, PreviewSource source, ThumbnailSize size, CancellationToken ct)
    {
        FileTypeInfo type;
        try
        {
            type = await _detector.DetectAsync(source.Path, source.Extension, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (SafeFile.IsIo(ex))
        {
            // Not cached: the file may become readable again.
            return new ThumbnailResult(ThumbnailStatus.Failed) { Failure = PreviewFailure.Unreadable, SourceStatus = SourceStatus.Inaccessible };
        }

        var provider = _providers.FirstOrDefault(p => p.CanCreateThumbnail(source, type));
        if (provider is null)
        {
            await StoreAsync(key, new ThumbnailCacheEntry(ThumbnailEntryKind.Failure, 0, 0, ReadOnlyMemory<byte>.Empty) { Failure = PreviewFailure.NotSupported }, ct).ConfigureAwait(false);
            return new ThumbnailResult(ThumbnailStatus.NotSupported);
        }

        var edge = size == ThumbnailSize.Small ? _limits.SmallThumbnailEdge : _limits.LargeThumbnailEdge;
        try
        {
            var image = await Guard.RunAsync(c => provider.CreateThumbnailAsync(source, type, edge, c), _limits.ThumbnailTimeout, ct).ConfigureAwait(false);
            var encoded = await WicImaging.EncodeAsync(image, png: image.HasTransparency(), ct).ConfigureAwait(false);
            var entry = new ThumbnailCacheEntry(ThumbnailEntryKind.Image, image.Width, image.Height, encoded);
            await StoreAsync(key, entry, ct).ConfigureAwait(false);
            return ToResult(entry, ThumbnailFreshness.Current);
        }
        catch (PreviewException ex)
        {
            _logger.LogInformation("Thumbnail not created ({Reason}) for item {ItemId}", ex.Reason, source.ItemId);
            // Check #2 (CHECK2-011): "the decoder is paused (breaker open) or could not be started" says nothing about the file; caching it
            // as "not supported" left every thumbnail requested meanwhile blank for good. It is transient like an unreadable file.
            if (ex.Reason is PreviewFailure.Unreadable or PreviewFailure.ChangedDuringRead or PreviewFailure.TimedOut
                || ex.InnerException is Isolation.MediaDecoderUnavailableException or System.ComponentModel.Win32Exception)
            {
                // Transient: do not remember the failure.
                return new ThumbnailResult(ThumbnailStatus.Failed) { Failure = ex.Reason };
            }

            var failure = new ThumbnailCacheEntry(ThumbnailEntryKind.Failure, 0, 0, ReadOnlyMemory<byte>.Empty) { Failure = ex.Reason };
            await StoreAsync(key, failure, ct).ConfigureAwait(false);
            return ToResult(failure, ThumbnailFreshness.Current);
        }
    }

    private async Task StoreAsync(string key, ThumbnailCacheEntry entry, CancellationToken ct)
    {
        try
        {
            await _cache.StoreAsync(key, entry, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A full or read-only cache must never break browsing; the thumbnail is still returned.
            _logger.LogWarning(ex, "Thumbnail could not be cached");
            return;
        }

        if (Interlocked.Increment(ref _storesSinceTrim) >= 64 || (_cache is ThumbnailCache disk && disk.IsOverLimit))
        {
            Interlocked.Exchange(ref _storesSinceTrim, 0);
            if (Interlocked.CompareExchange(ref _trimming, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _cache.TrimAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        _logger.LogWarning(ex, "Thumbnail cache trim failed");
                    }
                    finally
                    {
                        Volatile.Write(ref _trimming, 0);
                    }
                }, CancellationToken.None);
            }
        }
    }

    private static ThumbnailResult ToResult(ThumbnailCacheEntry entry, ThumbnailFreshness freshness) => entry.Kind switch
    {
        ThumbnailEntryKind.Image => new ThumbnailResult(ThumbnailStatus.Ready)
        {
            EncodedImage = entry.Payload,
            Width = entry.Width,
            Height = entry.Height,
            Freshness = freshness,
        },
        _ when entry.Failure == PreviewFailure.NotSupported => new ThumbnailResult(ThumbnailStatus.NotSupported),
        _ => new ThumbnailResult(ThumbnailStatus.Failed) { Failure = entry.Failure },
    };

    private sealed class Generation
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public Task<ThumbnailResult> Task { get; set; } = null!;

        public int Waiters { get; set; }

        public bool CancelRequested { get; set; }

        public bool Done { get; set; }
    }
}
