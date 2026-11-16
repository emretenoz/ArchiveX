using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Tests.Catalog;

public class SmartCollectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task Smart_collection_contents_follow_its_filter()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("fatura-ocak.pdf");
        await lib.AddReferencedAsync("tatil.jpg");

        var smart = await lib.Collections.CreateSmartAsync("Faturalar", new ItemQuery { Text = "fatura", Kind = FileKind.Document }, null, null, Ct);
        Assert.True(smart.IsSmart);

        var filter = (await lib.Collections.GetSmartFilterAsync(smart.Id, Ct))!;
        Assert.Equal(["fatura-ocak.pdf"], (await lib.Catalog.QueryItemsAsync(filter, Ct)).Items.Select(i => i.DisplayName));

        await lib.AddReferencedAsync("fatura-subat.pdf"); // new matching items appear without any membership change
        Assert.Equal(2, await lib.Catalog.CountItemsAsync(filter, Ct));
    }

    [Fact]
    public async Task Filter_round_trips_every_field_except_paging()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("Önemli", null, Ct);
        var manual = await lib.Collections.CreateAsync("Ev", null, null, Ct);
        var original = new ItemQuery
        {
            Text = "  tapu  ",
            Storage = Domain.Library.StoragePresence.Managed,
            FavoritesOnly = true,
            CollectionId = manual.Id,
            IncludeSubcollections = true,
            TagId = tag.Id,
            SourceId = Guid.CreateVersion7(),
            Kind = FileKind.Image,
            MinSizeBytes = 10,
            MaxSizeBytes = 20,
            AddedFromUtc = TestLibrary.Start,
            AddedBeforeUtc = TestLibrary.Start.AddDays(1),
            AddedWithinDays = 30,
            Sort = ItemSortField.Size,
            Descending = true,
            PageSize = 7,
            Cursor = "ignored",
            Trashed = true,
        };

        var smart = await lib.Collections.CreateSmartAsync("Hepsi", original, null, "açıklama", Ct);
        var stored = await lib.Collections.GetSmartFilterAsync(smart.Id, Ct);

        Assert.Equal(original with { Text = "tapu", PageSize = ItemQuery.DefaultPageSize, Cursor = null, Trashed = false }, stored);
        Assert.Equal("açıklama", (await lib.Collections.GetAsync(smart.Id, Ct))!.Description);
    }

    [Fact]
    public async Task Relative_date_stays_relative()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("new.txt");
        var smart = await lib.Collections.CreateSmartAsync("Son 7 gün", new ItemQuery { AddedWithinDays = 7 }, null, null, Ct);
        var filter = (await lib.Collections.GetSmartFilterAsync(smart.Id, Ct))!;
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(filter, Ct));

        lib.Clock.UtcNow = lib.Clock.UtcNow.AddDays(8);
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(filter, Ct));
    }

    [Fact]
    public async Task Smart_collections_cannot_have_manual_members()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.txt");
        var smart = await lib.Collections.CreateSmartAsync("Akıllı", new ItemQuery { Text = "a" }, null, null, Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Collections.AddItemsAsync(smart.Id, [item.Id], Ct));

        // The schema refuses it too, independent of the service.
        using var c = lib.Connections.Open();
        var ex = Assert.Throws<SqliteException>(() => Exec(c,
            $"INSERT INTO CollectionItems (collection_id, item_id, added_utc) VALUES ('{smart.Id:D}', '{item.Id:D}', 0)"));
        Assert.Contains("smart collection", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_requires_a_filter_and_no_members_for_smart_collections()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.txt");
        var manual = await lib.Collections.CreateAsync("Elle", null, null, Ct);
        await lib.Collections.AddItemsAsync(manual.Id, [item.Id], Ct);

        using var c = lib.Connections.Open();
        Assert.Throws<SqliteException>(() => Exec(c,
            "INSERT INTO Collections (id, name, is_smart, created_utc, modified_utc) VALUES ('x', 'x', 1, 0, 0)"));
        Assert.Throws<SqliteException>(() => Exec(c,
            $"UPDATE Collections SET is_smart = 1, smart_query_json = '{{\"version\":1}}' WHERE id = '{manual.Id:D}'"));
    }

    [Fact]
    public async Task Filter_cannot_target_a_smart_collection_and_manual_collections_have_no_filter()
    {
        using var lib = await TestLibrary.CreateAsync();
        var manual = await lib.Collections.CreateAsync("Elle", null, null, Ct);
        var smart = await lib.Collections.CreateSmartAsync("Akıllı", new ItemQuery { CollectionId = manual.Id }, null, null, Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Collections.CreateSmartAsync("Döngü", new ItemQuery { CollectionId = smart.Id }, null, null, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Collections.UpdateSmartFilterAsync(smart.Id, new ItemQuery { CollectionId = smart.Id }, Ct));
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Collections.CreateSmartAsync("Yok", new ItemQuery { CollectionId = Guid.CreateVersion7() }, null, null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Collections.UpdateSmartFilterAsync(manual.Id, new ItemQuery(), Ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => lib.Collections.CreateSmartAsync("Geçersiz", new ItemQuery { MinSizeBytes = -5 }, null, null, Ct));
        Assert.Null(await lib.Collections.GetSmartFilterAsync(manual.Id, Ct));
    }

    [Fact]
    public async Task Updating_the_filter_changes_contents()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("a.pdf");
        await lib.AddReferencedAsync("b.jpg");
        var smart = await lib.Collections.CreateSmartAsync("Tür", new ItemQuery { Kind = FileKind.Document }, null, null, Ct);

        await lib.Collections.UpdateSmartFilterAsync(smart.Id, new ItemQuery { Kind = FileKind.Image }, Ct);

        var filter = (await lib.Collections.GetSmartFilterAsync(smart.Id, Ct))!;
        Assert.Equal(["b.jpg"], (await lib.Catalog.QueryItemsAsync(filter, Ct)).Items.Select(i => i.DisplayName));
    }

    [Fact]
    public async Task Smart_collections_survive_restart_and_are_listed_with_manual_ones()
    {
        var dir = new TestDirectory();
        var first = await TestLibrary.CreateAsync(dir);
        var parent = await first.Collections.CreateAsync("Arşiv", null, null, Ct);
        var smartId = (await first.Collections.CreateSmartAsync("Büyük dosyalar", new ItemQuery { MinSizeBytes = 1_000_000 }, parent.Id, null, Ct)).Id;
        first.CloseKeepingFiles(); // simulated app exit

        using var reopened = await TestLibrary.CreateAsync(dir);
        var all = await reopened.Collections.ListAllAsync(Ct);
        Assert.Equal(["Arşiv", "Büyük dosyalar"], all.Select(c => c.Name));
        Assert.Equal([false, true], all.Select(c => c.IsSmart));
        Assert.Equal(all[0].Id, all[1].ParentId);
        Assert.Equal(1_000_000, (await reopened.Collections.GetSmartFilterAsync(smartId, Ct))!.MinSizeBytes);
    }

    [Fact]
    public async Task Member_and_tag_counts_ignore_trashed_items()
    {
        using var lib = await TestLibrary.CreateAsync();
        var a = await lib.AddReferencedAsync("a");
        var b = await lib.AddReferencedAsync("b");
        var collection = await lib.Collections.CreateAsync("K", null, null, Ct);
        var empty = await lib.Collections.CreateAsync("Boş", null, null, Ct);
        var tag = await lib.Tags.CreateAsync("E", null, Ct);
        await lib.Collections.AddItemsAsync(collection.Id, [a.Id, b.Id], Ct);
        await lib.Tags.AssignAsync(tag.Id, [a.Id, b.Id], Ct);
        await lib.Catalog.MoveToTrashAsync([b.Id], Ct);

        var members = await lib.Collections.CountMembersAsync(Ct);
        var tagged = await lib.Tags.CountItemsAsync(Ct);

        Assert.Equal(1, members[collection.Id]);
        Assert.False(members.ContainsKey(empty.Id));
        Assert.Equal(1, tagged[tag.Id]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"version\":99}")]
    [InlineData("{\"version\":1,\"minSizeBytes\":-1}")]
    [InlineData("{\"version\":1,\"sort\":42}")]
    public void Malformed_stored_filters_are_reported_not_guessed(string json) =>
        Assert.Throws<FormatException>(() => SmartFilterJson.Deserialize(json));
}
