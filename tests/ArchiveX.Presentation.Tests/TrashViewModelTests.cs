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
