using System.Buffers.Binary;
using System.Security.Cryptography;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using ArchiveX.Application.Settings;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview.Thumbnails;

/// <summary>
/// Thumbnail entries on disk under <c>&lt;data root&gt;\cache\thumbnails\ab\&lt;key&gt;.axt</c>, separate from the vault.
/// <list type="bullet">
/// <item>Keys are 64 lowercase hex characters (a SHA-256), so a key can never form a path outside the cache.</item>
/// <item>Each entry carries a header and a SHA-256 of its payload; a damaged entry is a miss and is removed.</item>
/// <item>Writes go to a temporary file in the same folder, then replace the entry atomically.</item>
/// <item>Least-recently-used entries are evicted once the size limit is exceeded (last use = file write time).</item>
/// <item>Deletion is limited to files whose full path is inside the cache folder and whose name matches the entry
///   or temporary-file pattern. Nothing else is ever deleted.</item>
/// </list>
/// </summary>
public sealed class ThumbnailCache : IThumbnailCache, IDisposable
{
    public const string EntryExtension = ".axt";
    public const string TempExtension = ".axt-tmp";
    private const int HeaderLength = 36;
    private const ushort FormatVersion = 1;
    private static readonly byte[] Magic = "AXTC"u8.ToArray();
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(1);

    private readonly string _root;
    private readonly string _anchor;
    private readonly string _relative;
    private readonly ISettingsService _settings;
    private readonly IClock _clock;
    private readonly ILogger<ThumbnailCache> _logger;
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private readonly Lock _lock = new();
    private Dictionary<string, (long Size, DateTime LastUse)>? _index;
    private long _total;
    private int _indexStarted;

    public ThumbnailCache(IAppPaths paths, ISettingsService settings, IClock clock, ILogger<ThumbnailCache> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _root = Path.GetFullPath(Path.Combine(paths.CacheDirectory, "thumbnails"));
        var dataRoot = Path.GetFullPath(paths.Root);
        (_anchor, _relative) = PathPolicy.IsWithin(dataRoot, _root, allowEqual: false)
            ? (dataRoot, Path.GetRelativePath(dataRoot, _root))
            : (_root, string.Empty);
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Directory => _root;

    public long LimitBytes => _settings.Current.ThumbnailCacheLimitBytes();

    public static bool IsValidKey(string? key) =>
        key is { Length: 64 } && key.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public async Task<ThumbnailCacheEntry?> TryGetAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = EntryPath(key);
        // Phase 8: a read does not wait for the usage index (built by listing every entry: ~3 s for 100,000 entries after a
        // restart, during which every visible row waited). The index is built in the background; until it exists, hits
        // simply do not refresh their LRU time. Stores, usage and trimming still wait for it.
        StartIndexBuild();
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Thumbnail cache entry could not be read; treating it as a miss");
            return null;
        }

        var entry = Parse(bytes);
        if (entry is null)
        {
            _logger.LogWarning("Damaged thumbnail cache entry {Key} removed", key);
            DeleteEntryFile(path, key);
            return null;
        }

        Touch(path, key, bytes.Length);
        return entry;
    }

    public async Task StoreAsync(string key, ThumbnailCacheEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var path = EntryPath(key);
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        var bytes = Serialize(entry);
        // Phase 9: the bucket folder is created and pinned; a link planted there is refused (UnsafePathException, an
        // IOException the thumbnail service treats as "not cached"), never written through.
        using (var bucket = OwnedDirectory.Open(_anchor, Path.Combine(_relative, key[..2])))
        {
            var tempName = key + "." + Guid.NewGuid().ToString("N")[..8] + TempExtension;
            try
            {
                await using (var stream = bucket.CreateNew(tempName, FileAccess.Write, FileOptions.Asynchronous))
                {
                    await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                bucket.MoveFile(tempName, bucket, Path.GetFileName(path), replace: true);
            }
            catch
            {
                TryDelete(bucket.PathOf(tempName));
                throw;
            }
        }

        lock (_lock)
        {
            if (_index is not null)
            {
                if (_index.TryGetValue(key, out var old))
                {
                    _total -= old.Size;
                }

                _index[key] = (bytes.Length, _clock.UtcNow.UtcDateTime);
                _total += bytes.Length;
            }
        }
    }

    public async Task<ThumbnailCacheUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            return new ThumbnailCacheUsage(_index!.Count, _total, LimitBytes, _root);
        }
    }

    /// <summary>True when the cache holds more than its limit (cheap; used to decide when to trim).</summary>
    public bool IsOverLimit
    {
        get
        {
            lock (_lock)
            {
                return _index is not null && _total > LimitBytes;
            }
        }
    }

    /// <remarks>Audit AUD-018: runs on the thread pool. Once the index is loaded, every step below is synchronous file work, and the
    /// callers are page handlers on the UI thread (Settings: smaller limit, Diagnostics: clear).</remarks>
    public Task<int> TrimAsync(CancellationToken cancellationToken = default) => Task.Run(() => TrimCoreAsync(cancellationToken), cancellationToken);

    private async Task<int> TrimCoreAsync(CancellationToken cancellationToken)
    {
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        var limit = LimitBytes;
        List<(string Key, long Size)> victims;
        lock (_lock)
        {
            if (_total <= limit)
            {
                return 0;
            }

            var target = (long)(limit * 0.9);
            var running = _total;
            victims = [];
            foreach (var (key, value) in _index!.OrderBy(kv => kv.Value.LastUse))
            {
                if (running <= target)
                {
                    break;
                }

                victims.Add((key, value.Size));
                running -= value.Size;
            }
        }

        var removed = 0;
        foreach (var (key, _) in victims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DeleteEntryFile(EntryPath(key), key))
            {
                removed++;
            }
        }

        _logger.LogInformation("Thumbnail cache trimmed: {Removed} entries removed (limit {Limit} bytes)", removed, limit);
        return removed;
    }

    /// <remarks>Audit AUD-018: runs on the thread pool (deletes every cache file).</remarks>
    public Task<int> ClearAsync(CancellationToken cancellationToken = default) => Task.Run(() => ClearCoreAsync(cancellationToken), cancellationToken);

    private async Task<int> ClearCoreAsync(CancellationToken cancellationToken)
    {
        await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var file in EnumerateOwnFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDelete(file) && file.EndsWith(EntryExtension, StringComparison.OrdinalIgnoreCase))
            {
                removed++;
            }
        }

        lock (_lock)
        {
            _index = new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal);
            _total = 0;
        }

        _logger.LogInformation("Thumbnail cache cleared: {Removed} entries removed", removed);
        return removed;
    }

    public void Dispose() => _indexGate.Dispose();

    // ------------------------------------------------------------------ entry format

    internal static byte[] Serialize(ThumbnailCacheEntry entry)
    {
        var payload = entry.Payload.Span;
        var bytes = new byte[HeaderLength + payload.Length];
        var span = bytes.AsSpan();
        Magic.CopyTo(span);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], FormatVersion);
        span[6] = (byte)entry.Kind;
        span[7] = (byte)(entry.Failure ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], entry.Width);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], entry.Height);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], payload.Length);
        SHA256.HashData(payload)[..16].CopyTo(span[20..]);
        payload.CopyTo(span[HeaderLength..]);
        return bytes;
    }

    internal static ThumbnailCacheEntry? Parse(byte[] bytes)
    {
        if (bytes.Length < HeaderLength || !bytes.AsSpan(0, 4).SequenceEqual(Magic)
            || BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)) != FormatVersion)
        {
            return null;
        }

        var kind = (ThumbnailEntryKind)bytes[6];
        var failure = bytes[7];
        var width = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        var height = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12));
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16));
        if (kind is not (ThumbnailEntryKind.Image or ThumbnailEntryKind.Failure) || length < 0 || HeaderLength + (long)length != bytes.Length)
        {
            return null;
        }

        var payload = bytes.AsMemory(HeaderLength, length);
        if (!SHA256.HashData(payload.Span).AsSpan(0, 16).SequenceEqual(bytes.AsSpan(20, 16)))
        {
            return null;
        }

        if (kind == ThumbnailEntryKind.Image && (width <= 0 || height <= 0 || length == 0))
        {
            return null;
        }

        return new ThumbnailCacheEntry(kind, width, height, payload)
        {
            Failure = kind == ThumbnailEntryKind.Failure && Enum.IsDefined((PreviewFailure)failure) ? (PreviewFailure)failure : null,
        };
    }

    // ------------------------------------------------------------------ files and index

    private string EntryPath(string key)
    {
        if (!IsValidKey(key))
        {
            throw new ArgumentException("Cache keys are 64 lowercase hex characters.", nameof(key));
        }

        return Path.Combine(_root, key[..2], key + EntryExtension);
    }

    /// <summary>Builds the in-memory index once (file sizes and last-use times) and removes stray temporary files.</summary>
    private void StartIndexBuild()
    {
        if (Volatile.Read(ref _index) is not null || Interlocked.Exchange(ref _indexStarted, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await EnsureIndexAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Volatile.Write(ref _indexStarted, 0); // the next request tries again
                _logger.LogWarning(ex, "Thumbnail cache index could not be built");
            }
        });
    }

    private async Task EnsureIndexAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _index) is not null)
        {
            return;
        }

        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_index is not null)
            {
                return;
            }

            var index = new Dictionary<string, (long, DateTime)>(StringComparer.Ordinal);
            long total = 0;
            await Task.Run(
                () =>
                {
                    // Size and time come from the directory listing itself (Phase 8: no extra metadata call per entry).
                    foreach (var (file, length, lastWrite) in EnumerateOwnFilesWithMetadata())
                    {
                        if (file.EndsWith(TempExtension, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDelete(file); // left behind by a crash during a write
                            continue;
                        }

                        index[Path.GetFileNameWithoutExtension(file)] = (length, lastWrite);
                        total += length;
                    }
                },
                cancellationToken).ConfigureAwait(false);

            lock (_lock)
            {
                _total = total;
                Volatile.Write(ref _index, index);
            }
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>Entry and temporary files directly inside the two-level cache layout. Links are not followed.</summary>
    private IEnumerable<string> EnumerateOwnFiles()
    {
        if (!System.IO.Directory.Exists(_root))
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 1,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        return System.IO.Directory.EnumerateFiles(_root, "*", options).Where(IsOwnFile);
    }

    /// <summary><see cref="EnumerateOwnFiles"/> with the size and write time the listing already returned.</summary>
    private IEnumerable<(string Path, long Length, DateTime LastWriteUtc)> EnumerateOwnFilesWithMetadata()
    {
        if (!System.IO.Directory.Exists(_root))
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 1,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
        };
        var entries = new System.IO.Enumeration.FileSystemEnumerable<(string, long, DateTime)>(
            _root,
            (ref System.IO.Enumeration.FileSystemEntry e) => (e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcDateTime),
            options)
        {
            ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry e) => !e.IsDirectory,
        };
        return entries.Where(e => IsOwnFile(e.Item1));
    }

    /// <summary>The single gate every deletion passes: inside the cache folder and named like a cache file.</summary>
    internal bool IsOwnFile(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileName(full);
        if (name.EndsWith(EntryExtension, StringComparison.Ordinal))
        {
            return IsValidKey(name[..^EntryExtension.Length]);
        }

        return name.EndsWith(TempExtension, StringComparison.Ordinal) && name.Length > 64 && IsValidKey(name[..64]);
    }

    private void Touch(string path, string key, long size)
    {
        var now = _clock.UtcNow.UtcDateTime;
        lock (_lock)
        {
            if (_index is null)
            {
                return;
            }

            if (_index.TryGetValue(key, out var current) && now - current.LastUse < TouchInterval)
            {
                return;
            }

            if (!_index.ContainsKey(key))
            {
                _total += size;
            }

            _index[key] = (size, now);
        }

        try
        {
            File.SetLastWriteTimeUtc(path, now); // persists LRU order across restarts
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // order is approximate if this fails
        }
    }

    private bool DeleteEntryFile(string path, string key)
    {
        var deleted = TryDelete(path);
        lock (_lock)
        {
            if (_index is not null && _index.Remove(key, out var old))
            {
                _total -= old.Size;
            }
        }

        return deleted;
    }

    private bool TryDelete(string path)
    {
        if (!IsOwnFile(path))
        {
            _logger.LogError("Refused to delete {Path}: not a thumbnail cache file", path);
            return false;
        }

        try
        {
            // By handle, inside the pinned bucket folder (or the cache root): a bucket swapped for a link is refused.
            var full = Path.GetFullPath(path);
            var relative = Path.GetRelativePath(_root, Path.GetDirectoryName(full)!);
            using var folder = OwnedDirectory.Open(_anchor, relative == "." ? _relative : Path.Combine(_relative, relative), create: false);
            return folder.DeleteFile(Path.GetFileName(full));
        }
        catch (UnsafePathException ex)
        {
            _logger.LogError(ex, "Refused to delete a thumbnail cache file: its folder is a link");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Thumbnail cache file could not be deleted");
            return false;
        }
    }
}
