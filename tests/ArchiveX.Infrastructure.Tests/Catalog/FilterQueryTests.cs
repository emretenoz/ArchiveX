using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>Search text, filters, sorting and keyset paging of <see cref="ILibraryCatalog.QueryItemsAsync"/>.</summary>
public class FilterQueryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string[]> Names(TestLibrary lib, ItemQuery query) =>
        (await lib.Catalog.QueryItemsAsync(query, Ct)).Items.Select(i => i.DisplayName).ToArray();

    private static async Task<string[]> SortedNames(TestLibrary lib, ItemQuery query) =>
        (await Names(lib, query)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Reads every page with a small page size and checks the count matches.</summary>
    private static async Task<List<LibraryItem>> AllPages(TestLibrary lib, ItemQuery query)
    {
        var all = new List<LibraryItem>();
        string? cursor = null;
        do
        {
            var page = await lib.Catalog.QueryItemsAsync(query with { Cursor = cursor, PageSize = 3 }, Ct);
            all.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(all.Count, await lib.Catalog.CountItemsAsync(query, Ct));
        Assert.Equal(all.Count, all.Select(i => i.Id).Distinct().Count());
        return all;
    }

    [Fact]
    public async Task Text_finds_names_by_prefix_and_by_substring()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("Yillik Rapor 2026.pdf");
        await lib.AddReferencedAsync("yillikrapor2025.docx");
        await lib.AddReferencedAsync("holiday.jpg");

        Assert.Equal(["Yillik Rapor 2026.pdf", "yillikrapor2025.docx"], await SortedNames(lib, new ItemQuery { Text = "rapor" }));
        Assert.Equal(["Yillik Rapor 2026.pdf"], await SortedNames(lib, new ItemQuery { Text = "rap 2026" }));
        Assert.Equal(["holiday.jpg"], await SortedNames(lib, new ItemQuery { Text = "  HOLI " }));
        Assert.Equal(3, await lib.Catalog.CountItemsAsync(new ItemQuery { Text = "   " }, Ct));
        Assert.Empty(await Names(lib, new ItemQuery { Text = "nothing-like-this" }));
    }

    [Theory]
    [InlineData("\"", 0)]
    [InlineData("rapor OR holiday", 0)]
    [InlineData("NEAR(rapor holiday)", 0)]
    [InlineData("*", 0)]
    [InlineData("rapor*", 1)]
    [InlineData("name:rapor", 0)]
    [InlineData("'; DROP TABLE LibraryItems; --", 0)]
    public async Task Query_syntax_and_sql_in_text_are_plain_text(string text, int expected)
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("rapor.pdf");
        await lib.AddReferencedAsync("holiday.jpg");

        // Terms are ANDed and operators are literal: "OR" is a word that no item contains.
        Assert.Equal(expected, (await Names(lib, new ItemQuery { Text = text })).Length);
        Assert.Equal(2, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct)); // nothing was dropped
    }

    [Fact]
    public async Task Relevance_puts_name_matches_before_description_matches()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("notes.txt", description: "tapu fotokopisi");
        await lib.AddReferencedAsync("Tapu.pdf");
        await lib.AddReferencedAsync("unrelated.png");

        var names = await Names(lib, new ItemQuery { Text = "tapu", Sort = ItemSortField.Relevance });

        Assert.Equal(["Tapu.pdf", "notes.txt"], names);
    }

    [Fact]
    public async Task Relevance_without_text_sorts_by_name()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("b.txt");
        await lib.AddReferencedAsync("a.txt");

        Assert.Equal(["a.txt", "b.txt"], await Names(lib, new ItemQuery { Sort = ItemSortField.Relevance }));
    }

    [Theory]
    [InlineData(ItemSortField.Name, false)]
    [InlineData(ItemSortField.Name, true)]
    [InlineData(ItemSortField.Added, true)]
    [InlineData(ItemSortField.Size, false)]
    [InlineData(ItemSortField.Relevance, false)]
    public async Task Filtered_text_results_page_through_every_match_exactly_once(ItemSortField sort, bool descending)
    {
        using var lib = await TestLibrary.CreateAsync();
        for (var i = 0; i < 20; i++)
        {
            // Mix of name and description matches gives several distinct relevance values.
            await lib.AddReferencedAsync(i % 3 == 0 ? $"fatura {i:D2}.pdf" : $"belge {i:D2}.pdf", size: 1000 + (i % 4), description: i % 2 == 0 ? "fatura" : null);
        }

        await lib.AddReferencedAsync("fatura.jpg"); // excluded by the kind filter

        var query = new ItemQuery { Text = "fatura", Kind = FileKind.Document, Sort = sort, Descending = descending };
        var all = await AllPages(lib, query);

        var expected = (await lib.Catalog.QueryItemsAsync(query with { PageSize = 500 }, Ct)).Items.Select(i => i.Id);
        Assert.Equal(expected, all.Select(i => i.Id));
        Assert.Equal(13, all.Count); // 7 name matches (0,3,...,18) + 10 description matches, 4 overlapping
        Assert.DoesNotContain(all, i => i.Extension != "pdf");
    }

    [Fact]
    public async Task Kind_filter_uses_the_extension()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("photo.JPG");
        await lib.AddReferencedAsync("clip.mp4");
        await lib.AddReferencedAsync("song.flac");
        await lib.AddReferencedAsync("contract.pdf");
        await lib.AddReferencedAsync("backup.7z");
        await lib.AddReferencedAsync("README");
        await lib.AddReferencedAsync("model.stl");

        Assert.Equal(["photo.JPG"], await SortedNames(lib, new ItemQuery { Kind = FileKind.Image }));
        Assert.Equal(["clip.mp4"], await SortedNames(lib, new ItemQuery { Kind = FileKind.Video }));
        Assert.Equal(["song.flac"], await SortedNames(lib, new ItemQuery { Kind = FileKind.Audio }));
        Assert.Equal(["contract.pdf"], await SortedNames(lib, new ItemQuery { Kind = FileKind.Document }));
        Assert.Equal(["backup.7z"], await SortedNames(lib, new ItemQuery { Kind = FileKind.Archive }));
        Assert.Equal(["README", "model.stl"], await SortedNames(lib, new ItemQuery { Kind = FileKind.Other }));
    }

    [Fact]
    public async Task Size_bounds_are_min_inclusive_and_max_exclusive()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("small", size: 999);
        await lib.AddReferencedAsync("edge", size: 1000);
        await lib.AddReferencedAsync("big", size: 5000);

        Assert.Equal(["edge"], await SortedNames(lib, new ItemQuery { MinSizeBytes = 1000, MaxSizeBytes = 5000 }));
        Assert.Equal(["big", "edge"], await SortedNames(lib, new ItemQuery { MinSizeBytes = 1000 }));
        Assert.Equal(["small"], await SortedNames(lib, new ItemQuery { MaxSizeBytes = 1000 }));
    }

    [Fact]
    public async Task Added_date_filters_absolute_and_relative()
    {
        using var lib = await TestLibrary.CreateAsync();
        var old = await lib.AddReferencedAsync("old");
        lib.Clock.UtcNow = lib.Clock.UtcNow.AddDays(10);
        var recent = await lib.AddReferencedAsync("recent");

        Assert.Equal(["recent"], await SortedNames(lib, new ItemQuery { AddedWithinDays = 7 }));
        Assert.Equal(["old"], await SortedNames(lib, new ItemQuery { AddedBeforeUtc = recent.AddedUtc }));
        Assert.Equal(["recent"], await SortedNames(lib, new ItemQuery { AddedFromUtc = old.AddedUtc.AddSeconds(1) }));
        Assert.Equal(["old"], await SortedNames(lib, new ItemQuery { AddedFromUtc = old.AddedUtc, AddedBeforeUtc = old.AddedUtc.AddSeconds(1) }));

        lib.Clock.UtcNow = lib.Clock.UtcNow.AddDays(30);
        Assert.Empty(await Names(lib, new ItemQuery { AddedWithinDays = 7 })); // evaluated at query time
    }

    [Fact]
    public async Task Source_filter_matches_items_under_a_registered_folder()
    {
        using var lib = await TestLibrary.CreateAsync();
        var folderA = Directory.CreateDirectory(lib.Directory.Combine("A")).FullName;
        var folderB = Directory.CreateDirectory(lib.Directory.Combine("B")).FullName;
        var sources = lib.Get<ISourceService>();
        var a = await sources.RegisterAsync(folderA, null, Ct);
        var b = await sources.RegisterAsync(folderB, null, Ct);
        await lib.Catalog.AddItemAsync(new NewLibraryItem("a1.txt", 1), new NewReferencedLocation(Path.Combine(folderA, "a1.txt"), 1) { SourceId = a.Id }, Ct);
        await lib.Catalog.AddItemAsync(new NewLibraryItem("b1.txt", 1), new NewReferencedLocation(Path.Combine(folderB, "b1.txt"), 1) { SourceId = b.Id }, Ct);
        await lib.AddReferencedAsync("loose.txt");

        Assert.Equal(["a1.txt"], await SortedNames(lib, new ItemQuery { SourceId = a.Id }));
        Assert.Equal(["b1.txt"], await SortedNames(lib, new ItemQuery { SourceId = b.Id, Text = "b1" }));
    }

    [Fact]
    public async Task Collection_filter_can_include_subcollections()
    {
        using var lib = await TestLibrary.CreateAsync();
        var parent = await lib.Collections.CreateAsync("Ev", null, null, Ct);
        var child = await lib.Collections.CreateAsync("Tapu", parent.Id, null, Ct);
        var grandchild = await lib.Collections.CreateAsync("2026", child.Id, null, Ct);
        var p = await lib.AddReferencedAsync("p.pdf");
        var c = await lib.AddReferencedAsync("c.pdf");
        var g = await lib.AddReferencedAsync("g.pdf");
        await lib.AddReferencedAsync("outside.pdf");
        await lib.Collections.AddItemsAsync(parent.Id, [p.Id], Ct);
        await lib.Collections.AddItemsAsync(child.Id, [c.Id], Ct);
        await lib.Collections.AddItemsAsync(grandchild.Id, [g.Id, c.Id], Ct);

        Assert.Equal(["p.pdf"], await SortedNames(lib, new ItemQuery { CollectionId = parent.Id }));
        Assert.Equal(["c.pdf", "g.pdf", "p.pdf"], await SortedNames(lib, new ItemQuery { CollectionId = parent.Id, IncludeSubcollections = true }));
        Assert.Equal(3, await lib.Catalog.CountItemsAsync(new ItemQuery { CollectionId = parent.Id, IncludeSubcollections = true }, Ct)); // c counted once
        Assert.Equal(["c.pdf", "g.pdf"], await SortedNames(lib, new ItemQuery { CollectionId = child.Id, IncludeSubcollections = true, Text = ".pdf" }));
    }

    [Fact]
    public async Task Filters_combine_with_and_and_exclude_trash()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("Önemli", "#FF0000", Ct);
        var match = await lib.AddReferencedAsync("fatura-ocak.pdf", size: 2000);
        var wrongSize = await lib.AddReferencedAsync("fatura-subat.pdf", size: 10);
        var trashed = await lib.AddReferencedAsync("fatura-mart.pdf", size: 2000);
        await lib.AddReferencedAsync("fatura-nisan.pdf", size: 2000); // not tagged
        await lib.Tags.AssignAsync(tag.Id, [match.Id, wrongSize.Id, trashed.Id], Ct);
        await lib.Catalog.SetFavoriteAsync([match.Id, wrongSize.Id, trashed.Id], true, Ct);
        await lib.Catalog.MoveToTrashAsync([trashed.Id], Ct);

        var query = new ItemQuery
        {
            Text = "fatura",
            TagId = tag.Id,
            FavoritesOnly = true,
            Kind = FileKind.Document,
            MinSizeBytes = 1000,
            Storage = StoragePresence.Referenced,
        };

        Assert.Equal(["fatura-ocak.pdf"], await SortedNames(lib, query));
        Assert.Equal(["fatura-mart.pdf"], await SortedNames(lib, query with { Trashed = true }));
        Assert.Empty(await Names(lib, query with { Storage = StoragePresence.Managed }));
    }

    private static readonly ItemQuery[] InvalidQueries =
    [
        new ItemQuery { MinSizeBytes = -1 },
        new ItemQuery { MinSizeBytes = 10, MaxSizeBytes = 10 },
        new ItemQuery { AddedFromUtc = TestLibrary.Start, AddedBeforeUtc = TestLibrary.Start },
        new ItemQuery { AddedWithinDays = 0 },
        new ItemQuery { Kind = (FileKind)99 },
        new ItemQuery { Sort = (ItemSortField)99 },
        new ItemQuery { Storage = (StoragePresence)8 },
    ];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Contradictory_filters_are_rejected(int index)
    {
        using var lib = await TestLibrary.CreateAsync();
        var query = InvalidQueries[index];

        await Assert.ThrowsAnyAsync<ArgumentException>(() => lib.Catalog.QueryItemsAsync(query, Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => lib.Catalog.CountItemsAsync(query, Ct));
    }

    [Fact]
    public async Task Text_search_stays_fast_on_a_larger_catalog()
    {
        using var lib = await TestLibrary.CreateAsync();
        for (var i = 0; i < 2000; i++)
        {
            await lib.Catalog.AddItemAsync(
                new NewLibraryItem($"IMG_{i:D5}.jpg", 1000 + i),
                new NewReferencedLocation(lib.PathFor($"IMG_{i:D5}.jpg"), 1000 + i),
                Ct);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var page = await lib.Catalog.QueryItemsAsync(new ItemQuery { Text = "IMG_00199", Sort = ItemSortField.Relevance, Kind = FileKind.Image }, Ct);
        var count = await lib.Catalog.CountItemsAsync(new ItemQuery { Text = "img", Kind = FileKind.Image, MinSizeBytes = 2000 }, Ct);
        stopwatch.Stop();

        Assert.Equal("IMG_00199.jpg", page.Items[0].DisplayName);
        Assert.Equal(1000, count);

        // Generous bound: a regression to a pathological plan (seconds) must fail, normal variance must not.
        Assert.True(stopwatch.ElapsedMilliseconds < 2000, $"Search took {stopwatch.ElapsedMilliseconds} ms.");
    }
}
