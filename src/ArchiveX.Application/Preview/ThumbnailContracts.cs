namespace ArchiveX.Application.Preview;

public enum ThumbnailSize
{
    /// <summary>List rows.</summary>
    Small = 0,

    /// <summary>Details pane.</summary>
    Large = 1,
}

public enum ThumbnailStatus
{
    Ready = 0,

    /// <summary>The content type has no thumbnail (a generic icon is shown).</summary>
    NotSupported,

    /// <summary>Decoding failed (corrupt or unsupported variant). Remembered until the file changes.</summary>
    Failed,

    /// <summary>The file cannot be read now and no earlier thumbnail is cached.</summary>
    Unavailable,

    /// <summary>Online-only cloud file: thumbnails never trigger a download.</summary>
    OnlineOnly,
}

public enum ThumbnailFreshness
{
    /// <summary>Made from (or confirmed against) the file as it is now.</summary>
    Current = 0,

    /// <summary>
    /// The file cannot be read now; this image was cached from the version the catalog last recorded and may be
    /// outdated. The UI must say so.
    /// </summary>
    CachedUnverified,
}

/// <summary>An encoded (PNG or JPEG) thumbnail image.</summary>
public sealed record ThumbnailResult(ThumbnailStatus Status)
{
    public ReadOnlyMemory<byte> EncodedImage { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public ThumbnailFreshness Freshness { get; init; }

    public PreviewFailure? Failure { get; init; }

    public SourceStatus SourceStatus { get; init; }
}

/// <summary>
/// Lazily creates and caches thumbnails. Concurrent requests for the same thumbnail share one generation;
/// generation runs on a bounded number of workers and stops when every requester has cancelled.
/// </summary>
public interface IThumbnailService
{
    Task<ThumbnailResult> GetAsync(Guid itemId, ThumbnailSize size, CancellationToken cancellationToken = default);
}

public enum ThumbnailEntryKind
{
    Image = 1,

    /// <summary>Generation failed for this exact content; do not retry until the content identity changes.</summary>
    Failure = 2,
}

/// <summary>One cache entry (derived, disposable data).</summary>
public sealed record ThumbnailCacheEntry(ThumbnailEntryKind Kind, int Width, int Height, ReadOnlyMemory<byte> Payload)
{
    public PreviewFailure? Failure { get; init; }
}

public sealed record ThumbnailCacheUsage(int EntryCount, long TotalBytes, long LimitBytes, string Directory);

/// <summary>
/// Disk cache of thumbnails under ArchiveX's cache folder, separate from the vault. Entries are self-validating
/// and written atomically; a damaged entry is treated as a miss and replaced. Clearing or trimming only ever deletes
/// cache entry files inside the cache folder.
/// </summary>
public interface IThumbnailCache
{
    /// <summary>Returns the entry, or null for a miss (including a damaged entry, which is removed).</summary>
    Task<ThumbnailCacheEntry?> TryGetAsync(string key, CancellationToken cancellationToken = default);

    Task StoreAsync(string key, ThumbnailCacheEntry entry, CancellationToken cancellationToken = default);

    Task<ThumbnailCacheUsage> GetUsageAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes least recently used entries until the cache is within its size limit. Returns the number removed.</summary>
    Task<int> TrimAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes every cache entry. Returns the number removed.</summary>
    Task<int> ClearAsync(CancellationToken cancellationToken = default);
}
