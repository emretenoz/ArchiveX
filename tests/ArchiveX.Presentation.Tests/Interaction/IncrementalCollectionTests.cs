using ArchiveX.App.Services;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Interaction;

/// <summary>Audit AUD-010 and incremental loading: one page request at a time, cancellation, failures.</summary>
public class IncrementalCollectionTests
{
    /// <summary>Pages of <c>size</c> numbers; each request waits for the test to release it.</summary>
    private sealed class ControlledPages(int size, int total)
    {
        private readonly Queue<TaskCompletionSource> _waiting = new();

        public int Requests { get; private set; }

        public PageLoader<int> Loader => async (cursor, ct) =>
        {
            Requests++;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Enqueue(gate);
            await gate.Task.WaitAsync(ct);
            var start = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
            var items = Enumerable.Range(start, Math.Min(size, total - start)).ToArray();
            var next = start + items.Length < total ? (start + items.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            return (items, next);
        };

        public void ReleaseOne() => _waiting.Dequeue().SetResult();

        public int Pending => _waiting.Count;
    }

    [Fact]
    public async Task A_second_request_while_a_page_is_loading_joins_the_same_request()
    {
        var pages = new ControlledPages(10, 100);
        var list = new IncrementalCollection<int>(pages.Loader, CancellationToken.None);

        var first = list.LoadNextPageAsync();
        var second = list.LoadNextPageAsync();

        Assert.Same(first, second);
        Assert.True(list.IsLoading);
        Assert.Equal(1, pages.Requests);
        pages.ReleaseOne();
        Assert.Equal(10, await second);
        Assert.Equal(10, list.Count);
        Assert.False(list.IsLoading);
    }

    [Fact]
    public async Task Waiting_for_a_row_beyond_the_loaded_ones_completes_while_a_page_is_in_flight()
    {
        // The preview's "Next" at the last loaded row while the list was loading spun forever (AUD-010).
        var pages = new ControlledPages(10, 100);
        var list = new IncrementalCollection<int>(pages.Loader, CancellationToken.None);
        var scroll = list.LoadNextPageAsync(); // the list control started a page

        var next = list.EnsureLoadedAsync(10);
        pages.ReleaseOne();
        await scroll;
        await Task.Yield();
        while (!next.IsCompleted && pages.Pending > 0)
        {
            pages.ReleaseOne();
            await Task.Yield();
        }

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(10, list[10]);
        Assert.Equal(2, pages.Requests);
    }

    [Fact]
    public async Task Ensure_loaded_stops_at_the_end_of_the_list()
    {
        var list = new IncrementalCollection<int>((cursor, _) => Task.FromResult<(IReadOnlyList<int>, string?)>(([1, 2, 3], null)), CancellationToken.None);

        Assert.False(await list.EnsureLoadedAsync(5));
        Assert.Equal(3, list.Count);
        Assert.False(list.HasMoreItems);
    }

    [Fact]
    public async Task A_superseded_collection_adds_nothing_and_stops()
    {
        using var cts = new CancellationTokenSource();
        var pages = new ControlledPages(10, 100);
        var list = new IncrementalCollection<int>(pages.Loader, cts.Token);
        var page = list.LoadNextPageAsync();

        await cts.CancelAsync();

        Assert.Equal(0, await page);
        Assert.Empty(list);
        Assert.False(list.HasMoreItems);
        Assert.True(list.IsCancelled);
        Assert.Equal(0, await list.LoadNextPageAsync());
        Assert.Equal(1, pages.Requests);
    }

    [Theory]
    [InlineData("disk")]
    [InlineData("denied")]
    [InlineData("db")]
    public async Task A_failed_page_is_reported_once_and_loading_stops(string kind)
    {
        Exception failure = kind switch
        {
            "disk" => Faults.DiskFull(),
            "denied" => Faults.AccessDenied(),
            _ => new Microsoft.Data.Sqlite.SqliteException("busy", 5),
        };
        var calls = 0;
        var list = new IncrementalCollection<int>((_, _) =>
        {
            calls++;
            return Task.FromException<(IReadOnlyList<int>, string?)>(failure);
        }, CancellationToken.None);
        var reported = new List<Exception>();
        list.LoadFailed += (_, ex) => reported.Add(ex);

        Assert.Equal(0, await list.LoadNextPageAsync());
        Assert.Equal(0, await list.LoadNextPageAsync());

        Assert.Same(failure, Assert.Single(reported));
        Assert.Equal(1, calls);
        Assert.False(list.HasMoreItems);
    }

    [Fact]
    public async Task Page_loaded_reports_each_new_page()
    {
        var pages = new ControlledPages(4, 10);
        var list = new IncrementalCollection<int>(pages.Loader, CancellationToken.None);
        var seen = new List<IReadOnlyList<int>>();
        list.PageLoaded += (_, rows) => seen.Add(rows);

        for (var i = 0; i < 3; i++)
        {
            var load = list.LoadNextPageAsync();
            pages.ReleaseOne();
            await load;
        }

        Assert.Equal([4, 4, 2], seen.Select(p => p.Count));
        Assert.Equal(Enumerable.Range(0, 10), list);
        Assert.False(list.HasMoreItems);
    }
}
