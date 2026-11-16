using ArchiveX.Application.Catalog;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

public class SearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string[]> Names(TestLibrary lib, string text, bool includeTrashed = false) =>
        (await lib.Search.SearchAsync(new SearchRequest(text) { IncludeTrashed = includeTrashed }, Ct))
            .Select(h => h.Item.DisplayName).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Finds_by_name_prefix_extension_and_description()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("Quarterly Report.pdf", description: "finance overview");
        await lib.AddReferencedAsync("holiday.jpg", description: "beach");

        Assert.Equal(["Quarterly Report.pdf"], await Names(lib, "quarterly"));
        Assert.Equal(["Quarterly Report.pdf"], await Names(lib, "quart"));
        Assert.Equal(["holiday.jpg"], await Names(lib, "jpg"));
        Assert.Equal(["Quarterly Report.pdf"], await Names(lib, "finance"));
        Assert.Equal(["Quarterly Report.pdf"], await Names(lib, "REPORT pdf"));
        Assert.Empty(await Names(lib, "report beach"));
    }

    [Fact]
    public async Task Turkish_text_is_found_without_special_characters()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("Şubat Faturası.pdf");
        await lib.AddReferencedAsync("ıslak zemin.jpg");
        await lib.AddReferencedAsync("İstanbul Gezisi.mp4");
        await lib.AddReferencedAsync("Öğrenci Çizelgesi.xlsx");

        Assert.Equal(["Şubat Faturası.pdf"], await Names(lib, "subat faturasi"));
        Assert.Equal(["ıslak zemin.jpg"], await Names(lib, "islak"));
        Assert.Equal(["ıslak zemin.jpg"], await Names(lib, "ıslak"));
        Assert.Equal(["İstanbul Gezisi.mp4"], await Names(lib, "istanbul"));
        Assert.Equal(["İstanbul Gezisi.mp4"], await Names(lib, "İSTANBUL"));
        Assert.Equal(["Öğrenci Çizelgesi.xlsx"], await Names(lib, "ogrenci cizelge"));
    }

    [Fact]
    public async Task Finds_by_path_tag_and_collection()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("scan001.tif");
        var tag = await lib.Tags.CreateAsync("Tapu", null, Ct);
        var collection = await lib.Collections.CreateAsync("Ev Belgeleri", null, null, Ct);

        await lib.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        await lib.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);

        Assert.Equal(["scan001.tif"], await Names(lib, "files")); // folder name in the path
        Assert.Equal(["scan001.tif"], await Names(lib, "tapu"));
        Assert.Equal(["scan001.tif"], await Names(lib, "belgeleri"));
    }

    [Fact]
    public async Task Index_follows_renames_of_items_tags_and_collections()
    {
        using var lib = await TestLibrary.CreateAsync();
        // The file name differs from the display name: the path stays searchable after a rename.
        var item = await lib.AddReferencedAsync("draft.docx", fileName: "doc-0001.docx");
        var tag = await lib.Tags.CreateAsync("eski", null, Ct);
        var collection = await lib.Collections.CreateAsync("Arşiv2025", null, null, Ct);
        await lib.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        await lib.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);

        await lib.Catalog.RenameAsync(item.Id, "final.docx", Ct);
        await lib.Tags.RenameAsync(tag.Id, "yeni", Ct);
        await lib.Collections.RenameAsync(collection.Id, "Arşiv2026", Ct);

        Assert.Empty(await Names(lib, "draft"));
        Assert.Empty(await Names(lib, "eski"));
        Assert.Empty(await Names(lib, "arsiv2025"));
        Assert.Equal(["final.docx"], await Names(lib, "final yeni arsiv2026"));
    }

    [Fact]
    public async Task Index_follows_removal_of_tags_and_memberships()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.txt");
        var tag = await lib.Tags.CreateAsync("geçici", null, Ct);
        var collection = await lib.Collections.CreateAsync("Kutu", null, null, Ct);
        await lib.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        await lib.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);

        await lib.Tags.DeleteAsync(tag.Id, Ct);
        await lib.Collections.RemoveItemsAsync(collection.Id, [item.Id], Ct);

        Assert.Empty(await Names(lib, "gecici"));
        Assert.Empty(await Names(lib, "kutu"));
        Assert.Equal(["a.txt"], await Names(lib, "a"));
    }

    [Fact]
    public async Task Trashed_items_are_hidden_unless_requested()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("old-invoice.pdf");
        await lib.Catalog.MoveToTrashAsync([item.Id], Ct);

        Assert.Empty(await Names(lib, "invoice"));
        Assert.Equal(["old-invoice.pdf"], await Names(lib, "invoice", includeTrashed: true));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"\"\"")]
    [InlineData("a OR b")]
    [InlineData("NEAR(a b)")]
    [InlineData("name:secret")]
    [InlineData("-report")]
    [InlineData("rep*ort")]
    [InlineData("^start")]
    [InlineData("'; DROP TABLE LibraryItems; --")]
    [InlineData("(((")]
    [InlineData("*")]
    [InlineData("AND")]
    public async Task User_input_is_never_interpreted_as_query_syntax(string text)
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("report.txt");

        var exception = await Record.ExceptionAsync(() => lib.Search.SearchAsync(new SearchRequest(text), Ct));

        Assert.Null(exception);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("!!! ---", null)]
    [InlineData("rapor", "\"rapor\"*")]
    [InlineData("a\"b", "\"a\"* \"b\"*")]
    [InlineData("name:x", "\"name\"* \"x\"*")]
    [InlineData("ıslak", "\"islak\"*")]
    public void Match_expression_quotes_every_term(string input, string? expected) =>
        Assert.Equal(expected, SqliteCatalogSearch.BuildMatchExpression(input));

    [Fact]
    public void Match_expression_limits_term_count()
    {
        var text = string.Join(' ', Enumerable.Range(0, 50).Select(i => "t" + i));

        var expression = SqliteCatalogSearch.BuildMatchExpression(text)!;

        Assert.Equal(16, expression.Split(' ').Length);
    }

    [Fact]
    public async Task Better_name_matches_rank_first()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("notes.txt", description: "budget mentioned here");
        await lib.AddReferencedAsync("budget.xlsx");

        var hits = await lib.Search.SearchAsync(new SearchRequest("budget"), Ct);

        Assert.Equal("budget.xlsx", hits[0].Item.DisplayName);
        Assert.True(hits[0].Rank >= hits[1].Rank);
    }

    [Fact]
    public async Task Rebuild_restores_a_damaged_index()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("alpha.txt");
        await lib.AddReferencedAsync("beta.txt");
        using (var c = lib.Connections.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM ItemSearch; DELETE FROM IndexDocuments;";
            cmd.ExecuteNonQuery();
        }

        Assert.Empty(await Names(lib, "alpha"));

        var count = await lib.Search.RebuildIndexAsync(Ct);

        Assert.Equal(2, count);
        Assert.Equal(["alpha.txt"], await Names(lib, "alpha"));
        Assert.True((await lib.Database.CheckIntegrityAsync(Ct)).IsHealthy);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public async Task Limit_is_bounded(int limit)
    {
        using var lib = await TestLibrary.CreateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            lib.Search.SearchAsync(new SearchRequest("x") { Limit = limit }, Ct));
    }
}
