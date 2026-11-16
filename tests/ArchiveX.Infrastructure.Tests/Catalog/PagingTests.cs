using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

public class PagingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<LibraryItem>> ReadAll(TestLibrary lib, ItemQuery query)
    {
        var all = new List<LibraryItem>();
        var pages = 0;
        string? cursor = null;
        do
        {
            var page = await lib.Catalog.QueryItemsAsync(query with { Cursor = cursor }, Ct);
            Assert.True(page.Items.Count <= query.PageSize);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
            Assert.True(++pages < 1000, "paging did not terminate");
        }
        while (cursor is not null);

        return all;
    }

    [Fact]
    public async Task Keyset_paging_returns_every_item_exactly_once_in_order()
    {
        using var lib = await TestLibrary.CreateAsync();
        var random = new Random(7);
        for (var i = 0; i < 230; i++)
        {
            // Duplicate display names and sizes on purpose: ties must be broken by id.
            await lib.AddReferencedAsync($"File-{random.Next(0, 40):D3}.txt", size: random.Next(0, 10), fileName: $"f{i}.txt");
        }

        foreach (var sort in Enum.GetValues<ItemSortField>())
        {
            foreach (var descending in new[] { false, true })
            {
                var query = new ItemQuery { Sort = sort, Descending = descending, PageSize = 17 };
                var all = await ReadAll(lib, query);

                Assert.Equal(230, all.Count);
                Assert.Equal(230, all.Select(i => i.Id).Distinct().Count());

                var expected = sort switch
                {
                    // Relevance without search text falls back to name order.
                    ItemSortField.Name or ItemSortField.Relevance => all.OrderBy(i => i.DisplayName.ToUpperInvariant(), StringComparer.Ordinal).ThenBy(i => i.Id.ToString("D"), StringComparer.Ordinal),
                    ItemSortField.Added => all.OrderBy(i => i.AddedUtc).ThenBy(i => i.Id.ToString("D"), StringComparer.Ordinal),
                    ItemSortField.Size => all.OrderBy(i => i.SizeBytes).ThenBy(i => i.Id.ToString("D"), StringComparer.Ordinal),
                    _ => throw new InvalidOperationException($"Add the expected order for {sort}."),
                };
                var expectedIds = expected.Select(i => i.Id).ToList();
                if (descending)
                {
                    expectedIds.Reverse();
                }

                Assert.Equal(expectedIds, all.Select(i => i.Id));
            }
        }
    }

    [Fact]
    public async Task Last_page_has_no_cursor()
    {
        using var lib = await TestLibrary.CreateAsync();
        for (var i = 0; i < 3; i++)
        {
            await lib.AddReferencedAsync($"f{i}.txt");
        }

        var page = await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 3 }, Ct);

        Assert.Equal(3, page.Items.Count);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task Cursor_from_a_different_sort_is_rejected()
    {
        using var lib = await TestLibrary.CreateAsync();
        for (var i = 0; i < 3; i++)
        {
            await lib.AddReferencedAsync($"f{i}.txt");
        }

        var page = await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 1 }, Ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 1, Sort = ItemSortField.Size, Cursor = page.NextCursor }, Ct));
    }

    [Theory]
    [InlineData("not-a-cursor")]
    [InlineData("")]
    [InlineData("MHwwfGFiY3x4")]
    public async Task Malformed_cursor_is_rejected(string cursor)
    {
        using var lib = await TestLibrary.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            lib.Catalog.QueryItemsAsync(new ItemQuery { Cursor = cursor }, Ct));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(ItemQuery.MaxPageSize + 1)]
    public async Task Page_size_is_bounded(int pageSize)
    {
        using var lib = await TestLibrary.CreateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = pageSize }, Ct));
    }
}
