using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

public class LibraryCatalogTests
{
    private static readonly ContentHash HashA = ContentHash.Parse(new string('a', 64));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ManagedBlob Blob(ContentHash hash, long size) => new()
    {
        Hash = hash,
        SizeBytes = size,
        RelativePath = ManagedBlob.RelativePathFor(hash),
        StoredUtc = TestLibrary.Start,
    };

    [Fact]
    public async Task Referenced_item_is_stored_with_derived_fields()
    {
        using var lib = await TestLibrary.CreateAsync();

        var item = await lib.AddReferencedAsync("Yıllık Rapor.PDF", size: 2048, description: "  Mali yıl  ");

        Assert.NotEqual(Guid.Empty, item.Id);
        Assert.Equal("Yıllık Rapor.PDF", item.DisplayName);
        Assert.Equal("pdf", item.Extension);
        Assert.Equal("Mali yıl", item.Description);
        Assert.Equal(2048, item.SizeBytes);
        Assert.Equal(StoragePresence.Referenced, item.Storage);
        Assert.Equal(AvailabilityStatus.Available, item.Availability);
        Assert.False(item.IsTrashed);

        var location = Assert.Single(await lib.Catalog.GetLocationsAsync(item.Id, Ct));
        Assert.Equal(StorageKind.Referenced, location.Kind);
        Assert.Equal(lib.PathFor("Yıllık Rapor.PDF"), location.Path);
        location.Validate();
    }

    [Fact]
    public async Task Same_path_cannot_be_added_twice_even_with_different_case()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("photo.jpg");

        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Catalog.AddItemAsync(
            new NewLibraryItem("photo.jpg", 1), new NewReferencedLocation(lib.PathFor("PHOTO.JPG"), 1), Ct));

        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task FindByPath_is_case_insensitive()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("Doc.txt");

        var found = await lib.Catalog.FindByPathAsync(lib.PathFor("doc.TXT").ToUpperInvariant(), Ct);

        Assert.Equal(item.Id, found?.Id);
        Assert.Null(await lib.Catalog.FindByPathAsync(lib.PathFor("other.txt"), Ct));
    }

    [Fact]
    public async Task Managed_item_requires_a_registered_blob()
    {
        using var lib = await TestLibrary.CreateAsync();

        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Catalog.AddItemAsync(
            new NewLibraryItem("x.bin", 5), new NewManagedLocation(HashA), Ct));

        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task Two_items_share_one_blob_and_keep_independent_metadata()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Catalog.RegisterBlobAsync(Blob(HashA, 500), Ct);

        var first = await lib.Catalog.AddItemAsync(new NewLibraryItem("a.bin", 500) { Description = "first" }, new NewManagedLocation(HashA), Ct);
        var second = await lib.Catalog.AddItemAsync(new NewLibraryItem("b.bin", 500) { Description = "second" }, new NewManagedLocation(HashA), Ct);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(StoragePresence.Managed, first.Storage);
        Assert.Equal(2, await lib.Catalog.GetBlobReferenceCountAsync(HashA, Ct));
        Assert.Equal("first", (await lib.Catalog.GetItemAsync(first.Id, Ct))!.Description);
        Assert.Equal("second", (await lib.Catalog.GetItemAsync(second.Id, Ct))!.Description);

        var stats = await lib.Statistics.GetAsync(Ct);
        Assert.Equal(500, stats.ManagedStoredBytes); // stored once
        Assert.Equal(2, stats.ManagedItemCount);
    }

    [Fact]
    public async Task Blob_registration_is_idempotent_but_rejects_conflicting_records()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.Catalog.RegisterBlobAsync(Blob(HashA, 10), Ct);
        await lib.Catalog.RegisterBlobAsync(Blob(HashA, 10), Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() => lib.Catalog.RegisterBlobAsync(Blob(HashA, 11), Ct));
        Assert.Equal(10, (await lib.Catalog.GetBlobAsync(HashA, Ct))!.SizeBytes);
    }

    [Fact]
    public async Task Item_can_have_both_a_reference_and_a_managed_copy()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("both.mp4", 500);
        await lib.Catalog.RegisterBlobAsync(Blob(HashA, 500), Ct);

        var managed = await lib.Catalog.AddLocationAsync(item.Id, new NewManagedLocation(HashA), Ct);

        Assert.Equal(StorageKind.Managed, managed.Kind);
        var reloaded = await lib.Catalog.GetItemAsync(item.Id, Ct);
        Assert.Equal(StoragePresence.Both, reloaded!.Storage);
        Assert.Equal(2, (await lib.Catalog.GetLocationsAsync(item.Id, Ct)).Count);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { Storage = StoragePresence.Managed }, Ct));
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { Storage = StoragePresence.Referenced }, Ct));
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { Storage = StoragePresence.Both }, Ct));
    }

    [Fact]
    public async Task Offline_location_keeps_item_offline_not_deleted_and_a_second_copy_keeps_it_available()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("external.raw");
        var location = Assert.Single(await lib.Catalog.GetLocationsAsync(item.Id, Ct));

        await lib.Catalog.SetLocationAvailabilityAsync(location.Id, AvailabilityStatus.Offline, null, Ct);
        Assert.Equal(AvailabilityStatus.Offline, (await lib.Catalog.GetItemAsync(item.Id, Ct))!.Availability);

        await lib.Catalog.RegisterBlobAsync(Blob(HashA, 100), Ct);
        await lib.Catalog.AddLocationAsync(item.Id, new NewManagedLocation(HashA), Ct);
        Assert.Equal(AvailabilityStatus.Available, (await lib.Catalog.GetItemAsync(item.Id, Ct))!.Availability);
    }

    [Fact]
    public async Task Trash_and_restore_never_touch_the_file_on_disk()
    {
        using var lib = await TestLibrary.CreateAsync();
        var path = lib.PathFor("real.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "user data", Ct);
        var item = await lib.Catalog.AddItemAsync(new NewLibraryItem("real.txt", 9), new NewReferencedLocation(path, 9), Ct);

        await lib.Catalog.MoveToTrashAsync([item.Id], Ct);

        Assert.True((await lib.Catalog.GetItemAsync(item.Id, Ct))!.IsTrashed);
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { Trashed = true }, Ct));
        Assert.Equal("user data", await File.ReadAllTextAsync(path, Ct));

        await lib.Catalog.RestoreFromTrashAsync([item.Id], Ct);

        Assert.False((await lib.Catalog.GetItemAsync(item.Id, Ct))!.IsTrashed);
        Assert.Equal("user data", await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task Bulk_operation_with_an_unknown_id_changes_nothing()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.txt");

        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Catalog.MoveToTrashAsync([item.Id, Guid.NewGuid()], Ct));

        Assert.False((await lib.Catalog.GetItemAsync(item.Id, Ct))!.IsTrashed);
    }

    [Fact]
    public async Task Rename_description_and_favorite_are_persisted()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("old.txt");

        await lib.Catalog.RenameAsync(item.Id, "  new name.txt ", Ct);
        await lib.Catalog.SetDescriptionAsync(item.Id, "desc", Ct);
        await lib.Catalog.SetFavoriteAsync([item.Id], true, Ct);

        var reloaded = (await lib.Catalog.GetItemAsync(item.Id, Ct))!;
        Assert.Equal("new name.txt", reloaded.DisplayName);
        Assert.Equal("desc", reloaded.Description);
        Assert.True(reloaded.IsFavorite);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery { FavoritesOnly = true }, Ct));

        await lib.Catalog.SetDescriptionAsync(item.Id, "   ", Ct);
        Assert.Null((await lib.Catalog.GetItemAsync(item.Id, Ct))!.Description);
    }

    [Fact]
    public async Task Invalid_input_is_rejected_before_touching_the_database()
    {
        using var lib = await TestLibrary.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => lib.Catalog.AddItemAsync(new NewLibraryItem("   ", 1), new NewReferencedLocation(lib.PathFor("x"), 1), Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => lib.Catalog.AddItemAsync(new NewLibraryItem("x", -1), new NewReferencedLocation(lib.PathFor("x"), 1), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => lib.Catalog.AddItemAsync(new NewLibraryItem("x", 1), new NewReferencedLocation("relative\\x", 1), Ct));
        await Assert.ThrowsAsync<CatalogNotFoundException>(() => lib.Catalog.RenameAsync(Guid.NewGuid(), "x", Ct));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task Trash_and_restore_are_recorded_in_activity_log()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.txt");

        await lib.Catalog.MoveToTrashAsync([item.Id], Ct);
        await lib.Catalog.RestoreFromTrashAsync([item.Id], Ct);

        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT group_concat(kind, ',') FROM (SELECT kind FROM ActivityLog ORDER BY id)";
        Assert.Equal("item.trashed,item.restored", cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Unicode_and_long_paths_are_stored_exactly()
    {
        using var lib = await TestLibrary.CreateAsync();
        var longPath = @"C:\" + string.Join('\\', Enumerable.Repeat("çok-uzun-klasör-adı-文档", 15)) + @"\dosya 📁.txt";
        Assert.True(longPath.Length > 260);

        var item = await lib.Catalog.AddItemAsync(new NewLibraryItem("dosya 📁.txt", 1), new NewReferencedLocation(longPath, 1), Ct);

        Assert.Equal(longPath, Assert.Single(await lib.Catalog.GetLocationsAsync(item.Id, Ct)).Path);
        Assert.Equal(item.Id, (await lib.Catalog.FindByPathAsync(longPath, Ct))?.Id);
    }
}
