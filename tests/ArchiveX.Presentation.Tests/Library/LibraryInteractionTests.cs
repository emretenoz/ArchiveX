using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Sources;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>Phase 11 library interactions: batch confirmations, state across navigation, editing, copying, layout.</summary>
public class LibraryInteractionTests
{
    [Fact]
    public async Task Batch_actions_on_several_items_need_a_confirmation_with_the_count_and_single_items_do_not()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "a.jpg", "b.jpg", "c.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);

        await vm.SetSelectionAsync([vm.Items[0]]);
        foreach (var action in Enum.GetValues<BatchAction>())
        {
            Assert.Null(vm.DescribeBatch(action, "Holiday"));
        }

        await vm.SetSelectionAsync(vm.Items.ToList());
        foreach (var action in Enum.GetValues<BatchAction>())
        {
            var confirmation = vm.DescribeBatch(action, "Holiday");
            Assert.NotNull(confirmation);
            Assert.Contains("3", confirmation.Title, StringComparison.Ordinal);
            Assert.True(confirmation.IsReversible);
            Assert.False(string.IsNullOrWhiteSpace(confirmation.Primary));
        }

        Assert.Contains("Holiday", vm.DescribeBatch(BatchAction.AddToCollection, "Holiday")!.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Batch_confirmations_exist_in_Turkish_with_the_count()
    {
        using var host = await PresentationHost.CreateAsync(language: "tr-TR");
        await LibraryViewModelTests.AddItemsAsync(host, "a.jpg", "b.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        await vm.SetSelectionAsync(vm.Items.ToList());

        var confirmation = vm.DescribeBatch(BatchAction.AddTag, "Tatil");

        Assert.NotNull(confirmation);
        Assert.Equal(host.Localizer.Format("Batch_TagTitle", "2", "Tatil"), confirmation.Title);
    }

    [Fact]
    public async Task Search_filters_sort_and_selection_are_restored_when_the_destination_is_shown_again()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "alpha 1.jpg", "alpha 2.jpg", "beta.jpg");
        var first = await LibraryViewModelTests.OpenAsync(host);
        first.SearchText = "alpha";
        await first.SearchNowAsync();
        first.SortIndex = 3; // size
        first.Descending = true;
        first.IsFilterPanelOpen = true;
        await first.RefreshAsync();
        var selected = first.Items.First(r => r.Name == "alpha 2.jpg");
        await first.SetSelectionAsync([selected]);
        first.SaveViewState(selected.Id);

        // Navigating away and back creates a new page and view model.
        var second = host.Get<LibraryViewModel>();
        var restored = new List<ItemRow>();
        second.SelectionRestoreRequested += (_, rows) => restored.AddRange(rows);
        await second.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));

        Assert.Equal("alpha", second.SearchText);
        Assert.Equal(3, second.SortIndex);
        Assert.True(second.Descending);
        Assert.True(second.IsFilterPanelOpen);
        Assert.Equal(2, second.Items.Count);
        Assert.Equal("alpha 2.jpg", Assert.Single(restored).Name);
        Assert.Equal(selected.Id, (await second.FindScrollAnchorAsync())?.Id);
    }

    [Fact]
    public async Task State_is_kept_per_destination_and_expires()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "alpha.jpg", "beta.jpg");
        var allFiles = await LibraryViewModelTests.OpenAsync(host);
        allFiles.SearchText = "alpha";
        await allFiles.SearchNowAsync();
        allFiles.SaveViewState(null);

        var favorites = await LibraryViewModelTests.OpenAsync(host, NavigationKeys.Favorites);
        Assert.Equal(string.Empty, favorites.SearchText);

        host.Library.Clock.UtcNow += host.Get<NavigationStateStore>().MaxAge + TimeSpan.FromMinutes(1);
        var later = await LibraryViewModelTests.OpenAsync(host);
        Assert.Equal(string.Empty, later.SearchText);
        Assert.Equal(2, later.Items.Count);
    }

    [Fact]
    public async Task A_remembered_selection_is_restored_on_later_pages_too()
    {
        using var host = await PresentationHost.CreateAsync();
        var names = Enumerable.Range(0, 450).Select(i => $"item {i:D3}.jpg").ToArray();
        await LibraryViewModelTests.AddItemsAsync(host, names);
        var first = await LibraryViewModelTests.OpenAsync(host);
        await first.Items.EnsureLoadedAsync(420);
        var far = first.Items[420];
        await first.SetSelectionAsync([far]);
        first.SaveViewState(far.Id);

        var second = host.Get<LibraryViewModel>();
        var restored = new List<ItemRow>();
        second.SelectionRestoreRequested += (_, rows) => restored.AddRange(rows);
        await second.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));
        Assert.Empty(restored); // not on the first page (200 rows)

        var anchor = await second.FindScrollAnchorAsync();
        Assert.Equal(far.Id, anchor?.Id);
        Assert.Equal(far.Id, Assert.Single(restored).Id);
    }

    [Fact]
    public async Task Editing_details_renames_the_item_in_the_catalog_but_not_the_file()
    {
        using var host = await PresentationHost.CreateAsync();
        var path = host.Library.PathFor("IMG_0001.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "jpeg", TestContext.Current.CancellationToken);
        await host.Library.AddReferencedAsync("IMG_0001.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        var row = vm.Items[0];
        await vm.SetSelectionAsync([row]);

        Assert.True(await vm.SaveDetailsAsync("  Beach sunset  ", " Taken in Kaş "));

        var item = await host.Library.Catalog.GetItemAsync(row.Id, TestContext.Current.CancellationToken);
        Assert.Equal("Beach sunset", item!.DisplayName);
        Assert.Equal("Taken in Kaş", item.Description);
        Assert.Equal("Beach sunset", row.Name); // same row, selection kept
        Assert.True(File.Exists(path)); // the file on disk keeps its name
        Assert.Equal(NoticeSeverity.Success, vm.MessageSeverity);
        Assert.Equal(("Beach sunset", "Taken in Kaş"), await vm.GetEditableDetailsAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task An_empty_name_is_refused_and_nothing_changes(string name)
    {
        using var host = await PresentationHost.CreateAsync();
        await host.Library.AddReferencedAsync("keep.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        await vm.SetSelectionAsync([vm.Items[0]]);

        Assert.False(await vm.SaveDetailsAsync(name, "x"));

        var item = await host.Library.Catalog.GetItemAsync(vm.Items[0].Id, TestContext.Current.CancellationToken);
        Assert.Equal("keep.jpg", item!.DisplayName);
        Assert.Null(item.Description);
        Assert.Equal(NoticeSeverity.Warning, vm.MessageSeverity);
    }

    [Fact]
    public async Task Copy_gives_one_referenced_path_per_selected_item()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "a.jpg", "b.jpg");
        var vm = await LibraryViewModelTests.OpenAsync(host);
        await vm.SetSelectionAsync(vm.Items.ToList());

        var text = await vm.GetCopyTextAsync();

        var lines = text!.Split(Environment.NewLine);
        Assert.Equal(2, lines.Length);
        Assert.Contains(host.Library.PathFor("a.jpg"), lines);
        Assert.Contains(host.Library.PathFor("b.jpg"), lines);
    }

    [Fact]
    public async Task Nothing_is_copied_without_a_selection()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = await LibraryViewModelTests.OpenAsync(host);

        Assert.Null(await vm.GetCopyTextAsync());
    }

    [Fact]
    public async Task The_list_or_grid_choice_is_saved_in_the_settings()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = await LibraryViewModelTests.OpenAsync(host);
        Assert.False(vm.IsGridView);

        vm.IsGridView = true;
        await WaitUntilAsync(() => host.Get<ISettingsService>().Current.LibraryLayout == LibraryLayout.Grid);

        Assert.True((await LibraryViewModelTests.OpenAsync(host)).IsGridView);
    }

    [Fact]
    public async Task Dropped_folders_are_registered_through_the_source_service_and_failures_are_reported_as_partial()
    {
        using var host = await PresentationHost.CreateAsync();
        var good = host.Library.Directory.Combine("photos");
        Directory.CreateDirectory(good);
        var vm = await LibraryViewModelTests.OpenAsync(host);

        await vm.RegisterFoldersAsync([good, host.Library.Directory.Combine("does-not-exist")]);

        var sources = await host.Get<ISourceService>().ListAsync(TestContext.Current.CancellationToken);
        Assert.Single(sources);
        Assert.Equal(NoticeSeverity.Warning, vm.MessageSeverity); // partial, not "success"
        Assert.Contains("photos", vm.Message, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }
}
