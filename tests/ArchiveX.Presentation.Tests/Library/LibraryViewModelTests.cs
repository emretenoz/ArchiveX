using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Organization;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>The library list: AUD-006 (disk-full and I/O errors become messages), searches, selection.</summary>
public class LibraryViewModelTests
{
    internal static async Task<LibraryViewModel> OpenAsync(PresentationHost host, string section = NavigationKeys.AllFiles)
    {
        var vm = host.Get<LibraryViewModel>();
        await vm.InitializeAsync(LibraryScope.FromParameter(section));
        return vm;
    }

    internal static async Task AddItemsAsync(PresentationHost host, params string[] names)
    {
        foreach (var name in names)
        {
            await host.Library.AddReferencedAsync(name);
        }
    }

    [Fact]
    public async Task Favorite_on_a_full_drive_shows_a_message_and_changes_nothing()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Fail<ILibraryCatalog>(m =>
            m.Name == nameof(ILibraryCatalog.SetFavoriteAsync) ? Faults.DiskFull() : null));
        await AddItemsAsync(host, "a.jpg", "b.jpg");
        var vm = await OpenAsync(host);
        await vm.SetSelectionAsync(vm.Items.ToList());

        await vm.SetFavoriteAsync(true); // used to escape the async void click handler and end the process (AUD-006)

        Assert.True(vm.HasMessage);
        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Text("Error_DiskFull"), vm.Message);
        Assert.All(vm.Items, r => Assert.False(r.IsFavorite));
    }

    [Fact]
    public async Task Creating_a_tag_on_a_full_drive_shows_a_message()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Fail<ITagService>(m =>
            m.Name == nameof(ITagService.CreateAsync) ? Faults.DiskFull() : null));
        await AddItemsAsync(host, "a.jpg");
        var vm = await OpenAsync(host);
        await vm.SetSelectionAsync([vm.Items[0]]);

        await vm.CreateAndAssignTagAsync("Holiday", null);

        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Text("Error_DiskFull"), vm.Message);
    }

    [Fact]
    public async Task A_list_that_cannot_be_read_shows_a_localized_message()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Fail<ILibraryCatalog>(m =>
            m.Name == nameof(ILibraryCatalog.QueryItemsAsync) ? new Microsoft.Data.Sqlite.SqliteException("SQLite Error 11: 'database disk image is malformed'.", 11) : null));

        var vm = await OpenAsync(host);

        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Format("Library_LoadFailed", host.Localizer.Text("Error_DatabaseCorrupt")), vm.Message);
        Assert.DoesNotContain("SQLite", vm.Message, StringComparison.Ordinal);
        Assert.False(vm.IsLoadingList);
    }

    [Fact]
    public async Task An_older_search_that_finishes_last_does_not_replace_the_newer_results()
    {
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = await PresentationHost.CreateAsync(s => s.Intercept<ILibraryCatalog>((m, args, inner) =>
        {
            if (m.Name == nameof(ILibraryCatalog.QueryItemsAsync) && args![0] is ItemQuery { Text: "alpha" })
            {
                return SlowAsync();

                async Task<Page<ArchiveX.Domain.Library.LibraryItem>> SlowAsync()
                {
                    await slow.Task;
                    return await (Task<Page<ArchiveX.Domain.Library.LibraryItem>>)inner()!;
                }
            }

            return inner();
        }));
        await AddItemsAsync(host, "alpha one.jpg", "alpha two.jpg", "beta.jpg");
        var vm = await OpenAsync(host);

        vm.SearchText = "alpha";
        var older = vm.SearchNowAsync();
        vm.SearchText = "beta";
        var newer = vm.SearchNowAsync();
        await newer;
        slow.SetResult();
        await older;
        await Task.Delay(400, TestContext.Current.CancellationToken); // let the typing delay (250 ms) run out as well

        var row = Assert.Single(vm.Items);
        Assert.Equal("beta.jpg", row.Name);
        Assert.Equal(1, vm.TotalCount);
    }

    [Fact]
    public async Task Selection_survives_a_refresh_for_rows_that_are_still_listed()
    {
        using var host = await PresentationHost.CreateAsync();
        await AddItemsAsync(host, "a.jpg", "b.jpg", "c.jpg");
        var vm = await OpenAsync(host);
        var restored = new List<ItemRow>();
        vm.SelectionRestoreRequested += (_, rows) => restored.AddRange(rows);
        await vm.SetSelectionAsync([vm.Items[0], vm.Items[2]]);

        await vm.RefreshAsync();

        Assert.Equal(["a.jpg", "c.jpg"], restored.Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.All(restored, r => Assert.Contains(r, vm.Items)); // the new rows, not the replaced ones
    }

    [Fact]
    public async Task A_selected_item_deleted_elsewhere_is_not_restored()
    {
        using var host = await PresentationHost.CreateAsync();
        await AddItemsAsync(host, "a.jpg", "b.jpg");
        var vm = await OpenAsync(host);
        var restored = new List<ItemRow>();
        vm.SelectionRestoreRequested += (_, rows) => restored.AddRange(rows);
        await vm.SetSelectionAsync(vm.Items.ToList());
        var gone = vm.Items.Single(r => r.Name == "b.jpg").Id;
        await host.Library.Catalog.MoveToTrashAsync([gone], TestContext.Current.CancellationToken);

        await vm.RefreshAsync();

        Assert.Equal("a.jpg", Assert.Single(restored).Name);
    }

    [Fact]
    public async Task Rapid_selection_changes_load_details_of_the_last_selected_item_only()
    {
        using var host = await PresentationHost.CreateAsync();
        await AddItemsAsync(host, "a.jpg", "b.jpg", "c.jpg");
        var vm = await OpenAsync(host);

        await Task.WhenAll(vm.Items.Select(r => vm.SetSelectionAsync([r])).ToArray());

        Assert.Equal("c.jpg", vm.SelectedName);
        Assert.True(vm.HasSingleSelection);
    }
}
