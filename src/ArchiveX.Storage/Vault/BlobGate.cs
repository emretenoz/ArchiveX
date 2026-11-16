using ArchiveX.Domain.Integrity;

namespace ArchiveX.Storage.Vault;

/// <summary>
/// Per-blob mutual exclusion inside this process. An import finalizing a blob (dedupe check, quarantine of a damaged
/// copy, rename into place) and a verification reading the same blob never overlap, so verification never reports a
/// blob as missing while an import is replacing it. Entries are reference counted and removed when unused.
/// </summary>
public sealed class BlobGate
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public async Task<IDisposable> AcquireAsync(ContentHash hash, CancellationToken cancellationToken)
    {
        if (hash.IsEmpty)
        {
            throw new ArgumentException("Hash is empty.", nameof(hash));
        }

        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(hash.Value, out entry!))
            {
                entry = new Entry();
                _entries[hash.Value] = entry;
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Release(hash.Value, entry, wasHeld: false);
            throw;
        }

        return new Lease(this, hash.Value, entry);
    }

    /// <summary>Number of blobs with a waiter or holder (tests).</summary>
    internal int ActiveEntries
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    private void Release(string key, Entry entry, bool wasHeld)
    {
        if (wasHeld)
        {
            entry.Semaphore.Release();
        }

        lock (_entries)
        {
            if (--entry.References == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed class Lease(BlobGate gate, string key, Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                gate.Release(key, entry, wasHeld: true);
            }
        }
    }
}
