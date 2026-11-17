using System.Collections.ObjectModel;
using System.Data.Common;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Data;
using Windows.Foundation;

namespace ArchiveX.App.Services;

/// <summary>
/// Observable collection that pulls pages on demand as a virtualized list scrolls,
/// so the UI never loads the whole catalog into memory. A collection that has been replaced by a newer query is
/// cancelled: its pending page request stops (the database statement is interrupted) and it loads nothing more.
/// </summary>
public sealed class IncrementalCollection<T> : ObservableCollection<T>, ISupportIncrementalLoading
{
    private readonly Func<string?, CancellationToken, Task<(IReadOnlyList<T> Items, string? Next)>> _loadPage;
    private readonly CancellationToken _cancellationToken;
    private string? _cursor;
    private bool _hasMore = true;
    private bool _loading;

    public IncrementalCollection(Func<string?, Task<(IReadOnlyList<T> Items, string? Next)>> loadPage)
        : this((cursor, _) => loadPage(cursor), CancellationToken.None)
    {
        ArgumentNullException.ThrowIfNull(loadPage);
    }

    public IncrementalCollection(Func<string?, CancellationToken, Task<(IReadOnlyList<T> Items, string? Next)>> loadPage, CancellationToken cancellationToken)
    {
        _loadPage = loadPage ?? throw new ArgumentNullException(nameof(loadPage));
        _cancellationToken = cancellationToken;
    }

    public event EventHandler<Exception>? LoadFailed;

    public bool HasMoreItems => _hasMore && !_cancellationToken.IsCancellationRequested;

    /// <summary>True while a page request is running (drives the list's loading indicator).</summary>
    public bool IsLoading => _loading;

    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) =>
        AsyncInfo.Run(_ => LoadNextPageAsync());

    /// <summary>
    /// Loads the next page. A caller that arrives while a page is already being loaded gets that same request (it used to
    /// get an already-completed empty result, so a caller looping "until enough rows are loaded" on the UI thread spun
    /// forever and the page in flight could never be delivered).
    /// </summary>
    public Task<LoadMoreItemsResult> LoadNextPageAsync()
    {
        if (_inFlight is { IsCompleted: false } running)
        {
            return running;
        }

        return _inFlight = LoadNextPageCoreAsync();
    }

    private Task<LoadMoreItemsResult>? _inFlight;

    private async Task<LoadMoreItemsResult> LoadNextPageCoreAsync()
    {
        if (_loading || !HasMoreItems)
        {
            return new LoadMoreItemsResult { Count = 0 };
        }

        _loading = true;
        try
        {
            var (items, next) = await _loadPage(_cursor, _cancellationToken);
            if (_cancellationToken.IsCancellationRequested)
            {
                return new LoadMoreItemsResult { Count = 0 };
            }

            foreach (var item in items)
            {
                Add(item);
            }

            _cursor = next;
            _hasMore = next is not null;
            return new LoadMoreItemsResult { Count = (uint)items.Count };
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer query: stop quietly.
            _hasMore = false;
            return new LoadMoreItemsResult { Count = 0 };
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _hasMore = false;
            LoadFailed?.Invoke(this, ex);
            return new LoadMoreItemsResult { Count = 0 };
        }
        finally
        {
            _loading = false;
        }
    }
}
