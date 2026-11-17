using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>Phase 11: dragging library items onto a manual collection (catalog only; every drop re-validated).</summary>
public class CollectionDropTests
{
    private static async Task<(PresentationHost Host, LibraryViewModel Vm, Guid Collection)> CreateAsync(int items = 3)
    {
        var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, Enumerable.Range(0, items).Select(i => $"photo {i}.jpg").ToArray());
        var collection = await host.Library.Collections.CreateAsync("Holiday", cancellationToken: TestContext.Current.CancellationToken);
        var vm = await LibraryViewModelTests.OpenAsync(host);
        return (host, vm, collection.Id);
    }

    private static async Task<IReadOnlyList<Guid>> MembersAsync(PresentationHost host, Guid collectionId)
    {
        var page = await host.Library.Catalog.QueryItemsAsync(new ItemQuery { CollectionId = collectionId, PageSize = 500 }, TestContext.Current.CancellationToken);
        return page.Items.Select(i => i.Id).ToList();
    }

    [Fact]
    public void A_payload_round_trips_only_inside_this_process_and_carries_no_paths()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var payload = ItemDragPayload.Create(ids)!;

        Assert.Equal(ids, ItemDragPayload.TryParse(payload));
        Assert.DoesNotContain("\\", payload, StringComparison.Ordinal);

        // A payload from another process (another token), plain text or garbage is refused.
        Assert.Null(ItemDragPayload.TryParse(Guid.NewGuid().ToString("N") + ";" + ids[0].ToString("N")));
        Assert.Null(ItemDragPayload.TryParse(@"C:\Users\someone\secret.docx"));
        Assert.Null(ItemDragPayload.TryParse(payload + ",not-a-guid"));
        Assert.Null(ItemDragPayload.TryParse(string.Empty));
        Assert.Null(ItemDragPayload.TryParse(null));
    }

    [Fact]
    public void Empty_and_oversized_drags_are_not_started()
    {
        Assert.Null(ItemDragPayload.Create([]));
        Assert.Null(ItemDragPayload.Create(Enumerable.Range(0, ItemDragPayload.MaxItems + 1).Select(_ => Guid.NewGuid()).ToArray()));
        Assert.NotNull(ItemDragPayload.Create(Enumerable.Range(0, ItemDragPayload.MaxItems).Select(_ => Guid.NewGuid()).ToArray()));
    }

    [Fact]
    public async Task Dropping_several_items_confirms_the_count_and_adds_exactly_those_items()
    {
        var (host, vm, collection) = await CreateAsync();
        using var _ = host;
        var dragged = vm.Items.Take(2).ToList();

        var payload = vm.BeginItemDrag(dragged);
        var plan = await vm.PlanCollectionDropAsync(collection, payload);

        Assert.NotNull(plan);
        Assert.Equal("Holiday", plan.CollectionName);
        Assert.Equal(dragged.Select(r => r.Id).Order(), plan.ItemIds.Order());
        var confirmation = vm.DescribeCollectionDrop(plan);
        Assert.NotNull(confirmation);
        Assert.Equal(host.Localizer.Format("Batch_CollectionTitle", "2", "Holiday"), confirmation.Title);

        Assert.Equal(2, await vm.DropOnCollectionAsync(plan));
        Assert.Equal(dragged.Select(r => r.Id).Order(), (await MembersAsync(host, collection)).Order());
        Assert.Equal(NoticeSeverity.Success, vm.MessageSeverity);
    }

    [Fact]
    public async Task A_single_item_drop_needs_no_confirmation_and_a_repeat_drop_reports_already_there()
    {
        var (host, vm, collection) = await CreateAsync();
        using var _ = host;
        var payload = vm.BeginItemDrag([vm.Items[0]]);

        var plan = (await vm.PlanCollectionDropAsync(collection, payload))!;
        Assert.Null(vm.DescribeCollectionDrop(plan));
        Assert.Equal(1, await vm.DropOnCollectionAsync(plan));

        var again = (await vm.PlanCollectionDropAsync(collection, payload))!;
        Assert.Equal(0, await vm.DropOnCollectionAsync(again));
        Assert.Equal(host.Localizer.Format("Library_AddedToCollection", 0, "Holiday", 1), vm.Message);
        Assert.Single(await MembersAsync(host, collection));
    }

    [Fact]
    public async Task Items_removed_since_the_drag_started_are_left_out_and_reported()
    {
        var (host, vm, collection) = await CreateAsync();
        using var _ = host;
        var payload = vm.BeginItemDrag(vm.Items.ToList());
        await host.Library.Catalog.MoveToTrashAsync([vm.Items[1].Id], TestContext.Current.CancellationToken);

        var plan = (await vm.PlanCollectionDropAsync(collection, payload))!;

        Assert.Equal(2, plan.ItemIds.Count);
        Assert.Equal(1, plan.Skipped);
        Assert.Contains(host.Localizer.Format("CollectionDrop_SkippedNote", "1"), vm.DescribeCollectionDrop(plan)!.Text, StringComparison.Ordinal);
        await vm.DropOnCollectionAsync(plan);
        Assert.Equal(NoticeSeverity.Warning, vm.MessageSeverity); // partial, never reported as full success
        Assert.DoesNotContain(vm.Items[1].Id, await MembersAsync(host, collection));
    }

    [Fact]
    public async Task A_smart_collection_or_a_deleted_collection_is_refused_and_nothing_changes()
    {
        var (host, vm, _) = await CreateAsync();
        using var __ = host;
        var smart = await host.Library.Collections.CreateSmartAsync("Images", new ItemQuery { Text = "photo" }, cancellationToken: TestContext.Current.CancellationToken);
        var gone = await host.Library.Collections.CreateAsync("Gone", cancellationToken: TestContext.Current.CancellationToken);
        await host.Library.Collections.DeleteAsync(gone.Id, TestContext.Current.CancellationToken);
        var payload = vm.BeginItemDrag(vm.Items.ToList());

        Assert.Null(await vm.PlanCollectionDropAsync(smart.Id, payload));
        Assert.Equal(host.Localizer.Format("CollectionDrop_Smart", "Images"), vm.Message);
        Assert.Null(await vm.PlanCollectionDropAsync(gone.Id, payload));
        Assert.Equal(host.Localizer.Text("CollectionDrop_TargetGone"), vm.Message);
    }

    [Fact]
    public async Task A_foreign_payload_is_refused_before_the_catalog_is_read()
    {
        var reads = 0;
        using var host = await PresentationHost.CreateAsync(s => s.Intercept<ILibraryCatalog>((m, args, inner) =>
        {
            if (m.Name == nameof(ILibraryCatalog.GetItemAsync))
            {
                Interlocked.Increment(ref reads);
            }

            return inner();
        }));
        var collection = await host.Library.Collections.CreateAsync("Holiday", cancellationToken: TestContext.Current.CancellationToken);
        var vm = await LibraryViewModelTests.OpenAsync(host);
        var item = await host.Library.AddReferencedAsync("a.jpg");
        reads = 0;

        Assert.Null(await vm.PlanCollectionDropAsync(collection.Id, Guid.NewGuid().ToString("N") + ";" + item.Id.ToString("N")));

        Assert.Equal(0, reads);
        Assert.Equal(host.Localizer.Text("CollectionDrop_NotItems"), vm.Message);
        Assert.Empty(await MembersAsync(host, collection.Id));
    }

    [Fact]
    public async Task A_drop_does_not_touch_the_files()
    {
        using var host = await PresentationHost.CreateAsync();
        var path = host.Library.PathFor("original.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "bytes", TestContext.Current.CancellationToken);
        var before = File.GetLastWriteTimeUtc(path);
        await host.Library.AddReferencedAsync("original.jpg");
        var collection = await host.Library.Collections.CreateAsync("Holiday", cancellationToken: TestContext.Current.CancellationToken);
        var vm = await LibraryViewModelTests.OpenAsync(host);

        var plan = (await vm.PlanCollectionDropAsync(collection.Id, vm.BeginItemDrag(vm.Items.ToList())))!;
        await vm.DropOnCollectionAsync(plan);

        Assert.Equal("bytes", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public async Task A_disk_full_write_is_reported_and_nothing_is_added()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Fail<ICollectionService>(m =>
            m.Name == nameof(ICollectionService.AddItemsAsync) ? Faults.DiskFull() : null));
        await host.Library.AddReferencedAsync("a.jpg");
        var collection = await host.Library.Collections.CreateAsync("Holiday", cancellationToken: TestContext.Current.CancellationToken);
        var vm = await LibraryViewModelTests.OpenAsync(host);

        var plan = (await vm.PlanCollectionDropAsync(collection.Id, vm.BeginItemDrag(vm.Items.ToList())))!;

        Assert.Equal(0, await vm.DropOnCollectionAsync(plan));
        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Text("Error_DiskFull"), vm.Message);
    }
}
