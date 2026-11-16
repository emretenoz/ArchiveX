using System.Collections.ObjectModel;
using System.Data.Common;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Data;
using Windows.Foundation;

namespace ArchiveX.App.Services;

/// <summary>
/// Observable collection that pulls pages on demand as a virtualized list scrolls,
/// so the UI never loads the whole catalog into memory.
/// </summary>
public sealed class IncrementalCollection<T> : ObservableCollection<T>, ISupportIncrementalLoading
{
    private readonly Func<string?, Task<(IReadOnlyList<T> Items, string? Next)>> _loadPage;
    private string? _cursor;
    private bool _hasMore = true;
    private bool _loading;

    public IncrementalCollection(Func<string?, Task<(IReadOnlyList<T> Items, string? Next)>> loadPage)
    {
        _loadPage = loadPage ?? throw new ArgumentNullException(nameof(loadPage));
    }

    public event EventHandler<Exception>? LoadFailed;

    public bool HasMoreItems => _hasMore;

    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) =>
        AsyncInfo.Run(_ => LoadNextPageAsync());

    public async Task<LoadMoreItemsResult> LoadNextPageAsync()
    {
        if (_loading || !_hasMore)
        {
            return new LoadMoreItemsResult { Count = 0 };
        }

        _loading = true;
        try
        {
            var (items, next) = await _loadPage(_cursor);
            foreach (var item in items)
            {
                Add(item);
            }

            _cursor = next;
            _hasMore = next is not null;
            return new LoadMoreItemsResult { Count = (uint)items.Count };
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
