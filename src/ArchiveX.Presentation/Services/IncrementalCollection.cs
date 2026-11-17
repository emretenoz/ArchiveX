using System.Collections.ObjectModel;
using System.Data.Common;

namespace ArchiveX.App.Services;

/// <summary>Loads one page: the rows and the cursor of the next page (null at the end).</summary>
public delegate Task<(IReadOnlyList<T> Items, string? Next)> PageLoader<T>(string? cursor, CancellationToken cancellationToken);

/// <summary>Creates the incremental collections view models expose. The app's factory returns a subclass the XAML list
/// recognises (ISupportIncrementalLoading); tests use <see cref="IncrementalCollectionFactory"/> itself.</summary>
public interface IIncrementalCollectionFactory
{
    IncrementalCollection<T> Create<T>(PageLoader<T> loadPage, CancellationToken cancellationToken);
}

/// <summary>Framework-independent factory (no automatic loading by a list control).</summary>
public class IncrementalCollectionFactory : IIncrementalCollectionFactory
{
    public virtual IncrementalCollection<T> Create<T>(PageLoader<T> loadPage, CancellationToken cancellationToken) =>
        new(loadPage, cancellationToken);
}

/// <summary>
/// Observable collection that pulls pages on demand as a virtualized list scrolls, so the UI never loads the whole catalog
/// into memory. A collection that has been replaced by a newer query is cancelled: its pending page request stops (the
/// database statement is interrupted) and it loads nothing more. Not thread-safe: used from the UI thread only.
/// </summary>
public class IncrementalCollection<T> : ObservableCollection<T>
{
    private readonly PageLoader<T> _loadPage;
    private readonly CancellationToken _cancellationToken;
    private string? _cursor;
    private bool _hasMore = true;
    private Task<int>? _inFlight;

    public IncrementalCollection(PageLoader<T> loadPage, CancellationToken cancellationToken)
    {
        _loadPage = loadPage ?? throw new ArgumentNullException(nameof(loadPage));
        _cancellationToken = cancellationToken;
    }

    /// <summary>A page request failed; the collection stops loading (no retry loop).</summary>
    public event EventHandler<Exception>? LoadFailed;

    /// <summary>Raised after a page was appended, with the new rows (used to re-select rows of a preserved selection).</summary>
    public event EventHandler<IReadOnlyList<T>>? PageLoaded;

    public bool HasMoreItems => _hasMore && !_cancellationToken.IsCancellationRequested;

    /// <summary>True while a page request is running (drives the list's loading indicator).</summary>
    public bool IsLoading => _inFlight is { IsCompleted: false };

    /// <summary>The query behind this collection was superseded (no further pages will load).</summary>
    public bool IsCancelled => _cancellationToken.IsCancellationRequested;

    /// <summary>
    /// Loads the next page and returns the number of rows added. A caller that arrives while a page is already being loaded
    /// gets that same request (audit AUD-010: returning an already-completed empty result made a caller that loops "until
    /// enough rows are loaded" spin on the UI thread forever, and the page in flight could never be delivered).
    /// </summary>
    public Task<int> LoadNextPageAsync()
    {
        if (_inFlight is { IsCompleted: false } running)
        {
            return running;
        }

        return _inFlight = LoadNextPageCoreAsync();
    }

    /// <summary>Loads pages until <paramref name="index"/> is loaded or the list ends; at most <paramref name="maxPages"/> pages.</summary>
    /// <returns>True when the row at <paramref name="index"/> exists.</returns>
    public async Task<bool> EnsureLoadedAsync(int index, int maxPages = 50)
    {
        for (var pages = 0; index >= Count && HasMoreItems && pages < maxPages; pages++)
        {
            await LoadNextPageAsync();
        }

        return index >= 0 && index < Count;
    }

    private async Task<int> LoadNextPageCoreAsync()
    {
        if (!HasMoreItems)
        {
            return 0;
        }

        try
        {
            var (items, next) = await _loadPage(_cursor, _cancellationToken);
            if (_cancellationToken.IsCancellationRequested)
            {
                return 0;
            }

            foreach (var item in items)
            {
                Add(item);
            }

            _cursor = next;
            _hasMore = next is not null;
            if (items.Count > 0)
            {
                PageLoaded?.Invoke(this, items);
            }

            return items.Count;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer query: stop quietly.
            _hasMore = false;
            return 0;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _hasMore = false;
            LoadFailed?.Invoke(this, ex);
            return 0;
        }
    }
}
