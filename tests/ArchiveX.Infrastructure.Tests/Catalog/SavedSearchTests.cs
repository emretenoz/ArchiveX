using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>
/// Phase 12 saved searches (smart collections with compound conditions, ADR-086): persistence of the structured definition,
/// compatibility with Phase 4 filters, references between smart collections, cycle prevention and tampered definitions.
/// </summary>
public class SavedSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SearchExpression Tag(Guid id) => SearchExpression.Of(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = id, Text = "t" });

    private static SearchExpression In(Guid id) => SearchExpression.Of(new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = id });

    private static SearchExpression Name(string text) => SearchExpression.Of(new SearchTerm(SearchField.Name, SearchComparison.Contains) { Text = text });

    private static string StoredJson(TestLibrary lib, Guid id)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT smart_query_json FROM Collections WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id.ToDb());
        return (string)cmd.ExecuteScalar()!;
    }

    private static void SetStoredJson(TestLibrary lib, Guid id, string json)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE Collections SET smart_query_json = $j WHERE id = $id";
        cmd.Parameters.AddWithValue("$j", json);
        cmd.Parameters.AddWithValue("$id", id.ToDb());
        cmd.ExecuteNonQuery();
    }

    private static async Task<string[]> Names(TestLibrary lib, ItemQuery query) =>
        (await lib.Catalog.QueryItemsAsync(query with { PageSize = 500 }, Ct)).Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Compound_conditions_are_stored_structured_and_read_back_identically()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("Vergi", null, Ct);
        var where = SearchExpression.All(
            SearchExpression.Any(Name("fatura"), Name("makbuz")),
            SearchExpression.Not(Tag(tag.Id)),
            SearchExpression.Of(new SearchTerm(SearchField.Size, SearchComparison.GreaterOrEqual) { Number = 1024 }),
            SearchExpression.Of(new SearchTerm(SearchField.Added, SearchComparison.WithinDays) { Number = 30 }));
        var filter = new ItemQuery { Text = "2025", Where = where, Sort = ItemSortField.Size, Descending = true };

        var smart = await lib.Collections.CreateSmartAsync("Faturalar", filter, null, null, Ct);

        var loaded = await lib.Collections.GetSmartFilterAsync(smart.Id, Ct);
        Assert.Equal(SmartFilterJson.FilterOnly(filter), loaded);
        var json = StoredJson(lib, smart.Id);
        Assert.Contains("\"version\":2", json, StringComparison.Ordinal);
        Assert.Contains("\"where\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("fatura makbuz", json, StringComparison.Ordinal); // structure, not display text
    }

    [Fact]
    public async Task A_filter_without_conditions_is_still_written_as_version_1()
    {
        using var lib = await TestLibrary.CreateAsync();
        var smart = await lib.Collections.CreateSmartAsync("Belgeler", new ItemQuery { Kind = FileKind.Document }, null, null, Ct);
        Assert.Contains("\"version\":1", StoredJson(lib, smart.Id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_phase_4_filter_loads_unchanged_and_returns_the_same_items()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("fatura-ocak.pdf", size: 5000);
        await lib.AddReferencedAsync("fatura-subat.jpg", size: 5000);
        await lib.AddReferencedAsync("tatil.pdf", size: 5000);
        var smart = await lib.Collections.CreateSmartAsync("x", new ItemQuery(), null, null, Ct);
        // Exactly what Phase 4-11 wrote (SmartFilterJson version 1).
        SetStoredJson(lib, smart.Id, "{\"version\":1,\"text\":\"fatura\",\"kind\":4,\"minSizeBytes\":1000,\"sort\":0}");

        var filter = (await lib.Collections.GetSmartFilterAsync(smart.Id, Ct))!;

        Assert.Equal(new ItemQuery { Text = "fatura", Kind = FileKind.Document, MinSizeBytes = 1000 }, filter);
        Assert.Equal(["fatura-ocak.pdf"], await Names(lib, filter));
    }

    [Fact]
    public async Task A_search_can_include_another_smart_collection_and_follows_its_changes()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("fatura.pdf");
        await lib.AddReferencedAsync("tatil.jpg");
        await lib.AddReferencedAsync("rapor.docx");
        var documents = await lib.Collections.CreateSmartAsync("Belgeler", new ItemQuery { Kind = FileKind.Document }, null, null, Ct);
        var outer = await lib.Collections.CreateSmartAsync("Belgeler ama fatura değil",
            new ItemQuery { Where = SearchExpression.All(In(documents.Id), SearchExpression.Not(Name("fatura"))) }, null, null, Ct);

        var outerFilter = (await lib.Collections.GetSmartFilterAsync(outer.Id, Ct))!;
        Assert.Equal(["rapor.docx"], await Names(lib, outerFilter));

        // Membership is dynamic: change the inner definition, the outer one follows without being saved again.
        await lib.Collections.UpdateSmartFilterAsync(documents.Id, new ItemQuery { Kind = FileKind.Image }, Ct);
        Assert.Equal(["tatil.jpg"], await Names(lib, outerFilter));
        await lib.AddReferencedAsync("deniz.png");
        Assert.Equal(["deniz.png", "tatil.jpg"], await Names(lib, outerFilter));

        // A deleted inner collection matches nothing; the outer search still runs.
        await lib.Collections.DeleteAsync(documents.Id, Ct);
        Assert.Empty(await Names(lib, outerFilter));
    }

    [Fact]
    public async Task Cycles_between_smart_collections_are_refused()
    {
        using var lib = await TestLibrary.CreateAsync();
        var a = await lib.Collections.CreateSmartAsync("A", new ItemQuery { Text = "a" }, null, null, Ct);
        var b = await lib.Collections.CreateSmartAsync("B", new ItemQuery { Where = In(a.Id) }, null, null, Ct);
        var c = await lib.Collections.CreateSmartAsync("C", new ItemQuery { Where = In(b.Id) }, null, null, Ct);

        await Assert.ThrowsAsync<CollectionCycleException>(() => lib.Collections.UpdateSmartFilterAsync(a.Id, new ItemQuery { Where = In(c.Id) }, Ct));
        await Assert.ThrowsAsync<CollectionCycleException>(() => lib.Collections.UpdateSmartFilterAsync(a.Id, new ItemQuery { Where = In(a.Id) }, Ct));
        Assert.Equal(new ItemQuery { Text = "a" }, await lib.Collections.GetSmartFilterAsync(a.Id, Ct)); // unchanged

        // The flat collection filter keeps the Phase 4 rule: manual collections only.
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Collections.CreateSmartAsync("D", new ItemQuery { CollectionId = a.Id }, null, null, Ct));
        // A reference must exist when it is saved.
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Collections.CreateSmartAsync("E", new ItemQuery { Where = In(Guid.CreateVersion7()) }, null, null, Ct));
    }

    [Fact]
    public async Task References_are_limited_in_depth()
    {
        using var lib = await TestLibrary.CreateAsync();
        var previous = await lib.Collections.CreateSmartAsync("L0", new ItemQuery { Text = "x" }, null, null, Ct);
        for (var level = 1; level < SearchExpressionSql.MaxSmartDepth; level++)
        {
            previous = await lib.Collections.CreateSmartAsync("L" + level, new ItemQuery { Where = In(previous.Id) }, null, null, Ct);
        }

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Collections.CreateSmartAsync("too deep", new ItemQuery { Where = In(previous.Id) }, null, null, Ct));
    }

    [Fact]
    public async Task A_tag_renamed_after_saving_still_matches()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("Vergi", null, Ct);
        var item = await lib.AddReferencedAsync("beyanname.pdf");
        await lib.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        var smart = await lib.Collections.CreateSmartAsync("Vergi işleri", new ItemQuery { Where = Tag(tag.Id) }, null, null, Ct);

        await lib.Tags.RenameAsync(tag.Id, "Vergi 2025", Ct);

        Assert.Equal(["beyanname.pdf"], await Names(lib, (await lib.Collections.GetSmartFilterAsync(smart.Id, Ct))!));
    }

    [Theory]
    [InlineData("{\"version\":3}")]
    [InlineData("{\"version\":1,\"where\":{\"term\":{\"field\":1,\"cmp\":0,\"text\":\"x\"}}}")]
    [InlineData("{\"version\":2,\"where\":{\"term\":{\"field\":99,\"cmp\":0,\"text\":\"x\"}}}")]
    [InlineData("{\"version\":2,\"where\":{\"term\":{\"field\":5,\"cmp\":0,\"num\":1}}}")]
    [InlineData("{\"version\":2,\"where\":{\"term\":{\"field\":7,\"cmp\":1}}}")]
    [InlineData("{\"version\":2,\"where\":{\"all\":[],\"term\":{\"field\":1,\"cmp\":0,\"text\":\"x\"}}}")]
    [InlineData("{\"version\":2,\"where\":{\"all\":[]}}")]
    [InlineData("{\"version\":2,\"where\":{\"not\":null}}")]
    [InlineData("{\"version\":2,\"where\":{\"any\":[null]}}")]
    [InlineData("{\"version\":2,\"where\":{}}")]
    public async Task A_tampered_definition_is_refused_and_never_breaks_other_searches(string json)
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("rapor.pdf");
        var tampered = await lib.Collections.CreateSmartAsync("bozuk", new ItemQuery { Text = "rapor" }, null, null, Ct);
        var outer = await lib.Collections.CreateSmartAsync("dış", new ItemQuery { Where = SearchExpression.Any(In(tampered.Id), Name("rapor")) }, null, null, Ct);
        SetStoredJson(lib, tampered.Id, json);

        await Assert.ThrowsAsync<FormatException>(() => lib.Collections.GetSmartFilterAsync(tampered.Id, Ct));
        Assert.Equal(2, (await lib.Collections.ListAllAsync(Ct)).Count);
        Assert.Equal(["rapor.pdf"], await Names(lib, (await lib.Collections.GetSmartFilterAsync(outer.Id, Ct))!)); // the broken reference matches nothing
    }

    [Fact]
    public async Task Deeply_nested_stored_json_is_refused()
    {
        using var lib = await TestLibrary.CreateAsync();
        var smart = await lib.Collections.CreateSmartAsync("x", new ItemQuery { Text = "a" }, null, null, Ct);
        var json = "{\"version\":2,\"where\":" + string.Concat(Enumerable.Repeat("{\"not\":", 60)) + "{\"term\":{\"field\":1,\"cmp\":0,\"text\":\"x\"}}" + new string('}', 60) + "}";
        SetStoredJson(lib, smart.Id, json);
        await Assert.ThrowsAsync<FormatException>(() => lib.Collections.GetSmartFilterAsync(smart.Id, Ct));
    }

    [Fact]
    public async Task Saved_searches_survive_a_restart()
    {
        using var dir = new TestDirectory();
        Guid id;
        var filter = new ItemQuery { Where = SearchExpression.Any(Name("rapor"), SearchExpression.Of(new SearchTerm(SearchField.Extension, SearchComparison.Equals) { Text = "md" })) };
        var first = await TestLibrary.CreateAsync(dir);
        await first.AddReferencedAsync("rapor.pdf");
        await first.AddReferencedAsync("notes.md");
        await first.AddReferencedAsync("photo.jpg");
        id = (await first.Collections.CreateSmartAsync("Kayıtlı", filter, null, null, Ct)).Id;
        await first.Collections.RenameAsync(id, "Kayıtlı arama", Ct);
        first.CloseKeepingFiles();

        using var second = await TestLibrary.CreateAsync(dir);
        Assert.Equal("Kayıtlı arama", (await second.Collections.GetAsync(id, Ct))!.Name);
        Assert.Equal(["notes.md", "rapor.pdf"], await Names(second, (await second.Collections.GetSmartFilterAsync(id, Ct))!));
        await second.Collections.DeleteAsync(id, Ct);
        Assert.Null(await second.Collections.GetAsync(id, Ct));
        Assert.Equal(3, await second.Catalog.CountItemsAsync(new ItemQuery(), Ct)); // deleting a saved search never touches items
    }

    [Fact]
    public async Task Smart_collections_refuse_manual_members()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.pdf");
        var smart = await lib.Collections.CreateSmartAsync("s", new ItemQuery { Where = Name("a") }, null, null, Ct);
        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Collections.AddItemsAsync(smart.Id, [item.Id], Ct));
        Assert.Throws<SqliteException>(() =>
        {
            using var c = lib.Connections.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO CollectionItems (collection_id, item_id, added_utc) VALUES ($c, $i, 0)";
            cmd.Parameters.AddWithValue("$c", smart.Id.ToDb());
            cmd.Parameters.AddWithValue("$i", item.Id.ToDb());
            cmd.ExecuteNonQuery();
        });
    }
}
