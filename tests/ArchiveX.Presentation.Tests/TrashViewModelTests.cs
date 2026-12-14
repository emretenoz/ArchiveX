using ArchiveX.App.ViewModels;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>Check #2 (CHECK2-001): ArchiveX Trash lists trashed items, says why, and restores them with an exact report.</summary>
public class TrashViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Trashed_items_are_listed_with_reason_and_path_and_can_be_restored(string language)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        var kept = await host.Library.AddReferencedAsync("kalsın.txt");
        var trashed = await host.Library.AddReferencedAsync("çöp ‮txt.exe");
        await host.Library.Catalog.MoveToTrashAsync([trashed.Id], Ct);
        var vm = host.Get<TrashViewModel>();

        await vm.LoadAsync();

        var row = Assert.Single(vm.Entries);
        Assert.Equal(trashed.Id, row.Id);
        Assert.DoesNotContain('‮', row.Name); // bidi override neutralised
        Assert.Equal(host.Localizer.Text("Trash_ReasonOther"), row.Reason);
        Assert.Contains(row.Path, row.AccessibleName, StringComparison.Ordinal);
        Assert.False(vm.IsEmpty);
        Assert.False(vm.CanRestore);

        vm.SelectedCount = 1;
        Assert.True(vm.CanRestore);
        await vm.RestoreAsync([row.Id]);

        Assert.Empty(vm.Entries);
        Assert.True(vm.IsEmpty);
        Assert.Equal(host.Localizer.Format("Trash_Restored", 1), vm.Message);
        Assert.Null((await host.Library.Catalog.GetItemAsync(trashed.Id, Ct))!.TrashedUtc);
        Assert.Null((await host.Library.Catalog.GetItemAsync(kept.Id, Ct))!.TrashedUtc);
    }

    // Check #2 final re-audit (RA-01): the folder of the selected items was removed and then renamed. Restore brings the folder and its
    // items back and says plainly that the folder must be located (no more "add that folder again", which was impossible here).
    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public async Task Restoring_items_of_a_removed_folder_that_moved_brings_it_back_and_says_to_locate_it(string language)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        var root = host.Library.Directory.Combine("Arşiv");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "rapor.txt"), "rapor", Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "not.txt"), "not", Ct);
        var source = await host.Get<ArchiveX.Application.Sources.ISourceService>().RegisterAsync(root, null, Ct);
        await host.Get<ArchiveX.Application.Sources.IFolderScanner>().ScanAsync(source.Id, null, Ct);
        var storage = host.Get<ArchiveX.Application.Sources.SourceStorageService>();
        await storage.RemoveWithItemsAsync(source.Id, Ct);
        while (await host.Get<ArchiveX.Application.Sources.ISourceStateStore>().RemoveBatchAsync(source.Id, 50, Ct) > 0)
        {
        }

        Directory.Move(root, root + " yeni");
        var vm = host.Get<TrashViewModel>();
        await vm.LoadAsync();
        Assert.Equal(2, vm.Entries.Count);
        var located = TrashViewModel.LocatableFolder(vm.Entries);
        Assert.Equal(source.Id, located?.Id); // "Locate folder…" is offered for this selection
        Assert.Null(TrashViewModel.LocatableFolder([]));

        vm.SelectedCount = 1;
        await vm.RestoreAsync([vm.Entries[0].Id]);

        Assert.Empty(vm.Entries);
        Assert.Equal(App.Services.NoticeSeverity.Warning, vm.MessageSeverity);
        Assert.Equal(string.Join(" ", host.Localizer.Format("Trash_Restored", 2), host.Localizer.Format("Trash_FolderBackLocate", root, 2)), vm.Message);
    }

    [Fact]
    public async Task Restoring_items_that_are_no_longer_in_trash_says_so()
    {
        using var host = await PresentationHost.CreateAsync();
        var item = await host.Library.AddReferencedAsync("a.txt");
        var vm = host.Get<TrashViewModel>();

        await vm.RestoreAsync([item.Id]);

        Assert.Equal(host.Localizer.Text("Trash_NothingRestored"), vm.Message);
        Assert.Equal(App.Services.NoticeSeverity.Warning, vm.MessageSeverity);
    }
}
