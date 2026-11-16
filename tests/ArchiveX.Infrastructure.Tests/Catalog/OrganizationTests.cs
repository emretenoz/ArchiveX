using ArchiveX.Application.Catalog;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

public class CollectionServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Nested_collections_are_listed_by_parent()
    {
        using var lib = await TestLibrary.CreateAsync();
        var root = await lib.Collections.CreateAsync("Projeler", null, null, Ct);
        var child = await lib.Collections.CreateAsync("2026", root.Id, "bu yıl", Ct);

        Assert.Equal([root.Id], (await lib.Collections.GetChildrenAsync(null, Ct)).Select(c => c.Id));
        var children = await lib.Collections.GetChildrenAsync(root.Id, Ct);
        Assert.Equal(child.Id, Assert.Single(children).Id);
        Assert.Equal("bu yıl", children[0].Description);
        Assert.Equal(root.Id, children[0].ParentId);
    }

    [Fact]
    public async Task Moving_into_self_or_descendant_is_prevented()
    {
        using var lib = await TestLibrary.CreateAsync();
        var a = await lib.Collections.CreateAsync("A", null, null, Ct);
        var b = await lib.Collections.CreateAsync("B", a.Id, null, Ct);
        var c = await lib.Collections.CreateAsync("C", b.Id, null, Ct);

        await Assert.ThrowsAsync<CollectionCycleException>(() => lib.Collections.MoveAsync(a.Id, c.Id, Ct));
        await Assert.ThrowsAsync<CollectionCycleException>(() => lib.Collections.MoveAsync(a.Id, a.Id, Ct));
        await Assert.ThrowsAsync<CollectionCycleException>(() => lib.Collections.MoveAsync(b.Id, c.Id, Ct));

        Assert.Null((await lib.Collections.GetAsync(a.Id, Ct))!.ParentId);

        await lib.Collections.MoveAsync(c.Id, null, Ct);
        await lib.Collections.MoveAsync(a.Id, c.Id, Ct);
        Assert.Equal(c.Id, (await lib.Collections.GetAsync(a.Id, Ct))!.ParentId);
    }

    [Fact]
    public async Task Adding_items_never_duplicates_items_or_locations()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("photo.jpg");
        var first = await lib.Collections.CreateAsync("Tatil", null, null, Ct);
        var second = await lib.Collections.CreateAsync("Aile", null, null, Ct);

        Assert.Equal(1, await lib.Collections.AddItemsAsync(first.Id, [item.Id], Ct));
        Assert.Equal(0, await lib.Collections.AddItemsAsync(first.Id, [item.Id], Ct)); // idempotent
        Assert.Equal(1, await lib.Collections.AddItemsAsync(second.Id, [item.Id, item.Id], Ct));

        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Single(await lib.Catalog.GetLocationsAsync(item.Id, Ct));
        Assert.Equal(2, (await lib.Collections.GetCollectionsForItemAsync(item.Id, Ct)).Count);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { CollectionId = first.Id }, Ct));
    }

    [Fact]
    public async Task Deleting_a_collection_keeps_its_items()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("keep.pdf");
        var collection = await lib.Collections.CreateAsync("Geçici", null, null, Ct);
        await lib.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);

        await lib.Collections.DeleteAsync(collection.Id, Ct);

        Assert.Null(await lib.Collections.GetAsync(collection.Id, Ct));
        Assert.NotNull(await lib.Catalog.GetItemAsync(item.Id, Ct));
        Assert.False((await lib.Catalog.GetItemAsync(item.Id, Ct))!.IsTrashed);
        Assert.Empty(await lib.Collections.GetCollectionsForItemAsync(item.Id, Ct));
    }

    [Fact]
    public async Task Collection_with_children_cannot_be_deleted()
    {
        using var lib = await TestLibrary.CreateAsync();
        var parent = await lib.Collections.CreateAsync("P", null, null, Ct);
        await lib.Collections.CreateAsync("Child", parent.Id, null, Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Collections.DeleteAsync(parent.Id, Ct));
        Assert.NotNull(await lib.Collections.GetAsync(parent.Id, Ct));
    }

    [Fact]
    public async Task Unknown_parent_or_item_is_rejected()
    {
        using var lib = await TestLibrary.CreateAsync();
        var collection = await lib.Collections.CreateAsync("X", null, null, Ct);

        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Collections.CreateAsync("Y", Guid.NewGuid(), null, Ct));
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Collections.AddItemsAsync(collection.Id, [Guid.NewGuid()], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Collections.CreateAsync("  ", null, null, Ct));
    }
}

public class TagServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Tag_names_are_unique_case_insensitively()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Tags.CreateAsync("Önemli", "#ff0000", Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Tags.CreateAsync("ÖNEMLİ".Replace('İ', 'I'), null, Ct));
        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Tags.CreateAsync(" önemli ", null, Ct));

        var tag = Assert.Single(await lib.Tags.ListAsync(Ct));
        Assert.Equal("#FF0000", tag.Color);
    }

    [Fact]
    public async Task Rename_to_existing_name_is_rejected()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Tags.CreateAsync("a", null, Ct);
        var b = await lib.Tags.CreateAsync("b", null, Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Tags.RenameAsync(b.Id, "A", Ct));
    }

    [Fact]
    public async Task Assign_unassign_and_filter()
    {
        using var lib = await TestLibrary.CreateAsync();
        var one = await lib.AddReferencedAsync("1.txt");
        var two = await lib.AddReferencedAsync("2.txt");
        var tag = await lib.Tags.CreateAsync("work", null, Ct);

        Assert.Equal(2, await lib.Tags.AssignAsync(tag.Id, [one.Id, two.Id], Ct));
        Assert.Equal(0, await lib.Tags.AssignAsync(tag.Id, [one.Id], Ct));
        Assert.Equal(2, await lib.Catalog.CountItemsAsync(new ItemQuery { TagId = tag.Id }, Ct));

        Assert.Equal(1, await lib.Tags.UnassignAsync(tag.Id, [two.Id], Ct));
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { TagId = tag.Id }, Ct));
        Assert.Equal("work", Assert.Single(await lib.Tags.GetTagsForItemAsync(one.Id, Ct)).Name);
    }

    [Fact]
    public async Task Deleting_a_tag_keeps_items()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("x.txt");
        var tag = await lib.Tags.CreateAsync("temp", null, Ct);
        await lib.Tags.AssignAsync(tag.Id, [item.Id], Ct);

        await lib.Tags.DeleteAsync(tag.Id, Ct);

        Assert.Empty(await lib.Tags.ListAsync(Ct));
        Assert.NotNull(await lib.Catalog.GetItemAsync(item.Id, Ct));
    }

    [Fact]
    public async Task Color_can_be_changed_and_cleared()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("c", null, Ct);

        await lib.Tags.SetColorAsync(tag.Id, "#0e8c96", Ct);
        Assert.Equal("#0E8C96", Assert.Single(await lib.Tags.ListAsync(Ct)).Color);

        await lib.Tags.SetColorAsync(tag.Id, null, Ct);
        Assert.Null(Assert.Single(await lib.Tags.ListAsync(Ct)).Color);

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Tags.SetColorAsync(tag.Id, "blue", Ct));
    }
}

public class StatisticsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Empty_library_reports_zero_everywhere()
    {
        using var lib = await TestLibrary.CreateAsync();

        Assert.Equal(new CatalogStatistics(0, 0, 0, 0, 0, 0, 0, 0, 0), await lib.Statistics.GetAsync(Ct));
    }

    [Fact]
    public async Task Referenced_bytes_are_separate_from_managed_storage()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("big.mkv", size: 5_000_000_000);
        var trashed = await lib.AddReferencedAsync("gone.mkv", size: 7);
        await lib.Catalog.MoveToTrashAsync([trashed.Id], Ct);
        await lib.Collections.CreateAsync("c", null, null, Ct);
        await lib.Tags.CreateAsync("t", null, Ct);

        var stats = await lib.Statistics.GetAsync(Ct);

        Assert.Equal(1, stats.ItemCount);
        Assert.Equal(1, stats.ReferencedItemCount);
        Assert.Equal(0, stats.ManagedItemCount);
        Assert.Equal(1, stats.TrashedItemCount);
        Assert.Equal(5_000_000_000, stats.ReferencedBytes);
        Assert.Equal(0, stats.ManagedStoredBytes);
        Assert.Equal(1, stats.CollectionCount);
        Assert.Equal(1, stats.TagCount);
    }
}
