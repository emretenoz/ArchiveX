using ArchiveX.App.ViewModels;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Presentation.Tests.Support;
using ArchiveX.Tests.Support;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>
/// Phase 15: the Referenced Folders page and the details pane explain storage states in words (English and Turkish), offer only
/// the actions that fit, and never change anything without the user: unverified storage needs confirmation, removal of a folder
/// with items is explicit. Real library and services; unplugged storage is scripted.
/// </summary>
public class SourcesStorageViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PresentationHost Host, ScriptedStorageInspector Storage, string Root, Source Source)> CreateAsync(string language = "en-US")
    {
        var storage = new ScriptedStorageInspector();
        var host = await PresentationHost.CreateAsync(s => ScriptedStorageInspector.Register(s, storage), language);
        var root = host.Library.Directory.Combine("Arşiv");
        Directory.CreateDirectory(Path.Combine(root, "Alt"));
        await File.WriteAllBytesAsync(Path.Combine(root, "a.txt"), [1, 2, 3], Ct);
        await File.WriteAllBytesAsync(Path.Combine(root, "Alt", "b.txt"), [4, 5], Ct);
        var source = await host.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await host.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        return (host, storage, root, source);
    }

    [Fact]
    public async Task An_available_folder_shows_its_storage_type_state_and_capacity()
    {
        var (host, _, _, _) = await CreateAsync();
        using var _h = host;
        var vm = host.Get<SourcesViewModel>();

        await vm.LoadAsync();

        var row = Assert.Single(vm.Sources);
        Assert.Equal("Local disk", row.ClassText);
        Assert.Equal("Available", row.StateText);
        Assert.Matches(@"free of", row.CapacityText);
        Assert.StartsWith("Checked ", row.CheckedText, StringComparison.Ordinal);
        Assert.False(row.NeedsAttention);
        Assert.NotEmpty(row.StateGlyph);
    }

    [Fact]
    public async Task An_unplugged_drive_is_explained_and_its_copies_say_why_they_are_offline()
    {
        var (host, storage, root, source) = await CreateAsync();
        using var _h = host;
        storage.Override = _ => ScriptedStorageInspector.Absent();
        await host.Get<SourceStorageService>().CheckAsync(source.Id, false, Ct);
        var vm = host.Get<SourcesViewModel>();

        await vm.LoadAsync();
        vm.Selected = vm.Sources[0];

        Assert.Equal("Drive not connected", vm.Selected.StateText);
        Assert.True(vm.SelectedNeedsAttention);
        Assert.Contains("shown as offline", vm.SelectedAttention, StringComparison.Ordinal);
        Assert.False(vm.CanConfirmIdentity);

        var library = host.Get<LibraryViewModel>();
        var item = (await host.Library.Catalog.FindByPathAsync(Path.Combine(root, "a.txt"), Ct))!;
        await library.InitializeAsync(ArchiveX.App.Navigation.LibraryScope.FromParameter("AllFiles"));
        await library.SetSelectionAsync([library.Items.First(i => i.Id == item.Id)]);
        Assert.Equal("Offline — drive not connected", Assert.Single(library.Locations).AvailabilityText);
    }

    [Fact]
    public async Task A_silent_share_and_denied_access_read_differently()
    {
        var (host, storage, root, source) = await CreateAsync();
        using var _h = host;
        var library = host.Get<LibraryViewModel>();
        var item = (await host.Library.Catalog.FindByPathAsync(Path.Combine(root, "a.txt"), Ct))!;

        storage.Override = _ => ScriptedStorageInspector.Unreachable();
        await host.Get<SourceStorageService>().CheckAsync(source.Id, false, Ct);
        await library.InitializeAsync(ArchiveX.App.Navigation.LibraryScope.FromParameter("AllFiles"));
        await library.SetSelectionAsync([library.Items.First(i => i.Id == item.Id)]);
        Assert.Equal("Offline — network share not reachable", Assert.Single(library.Locations).AvailabilityText);

        storage.Override = _ => ScriptedStorageInspector.Denied();
        await host.Get<SourceStorageService>().CheckAsync(source.Id, false, Ct);
        await library.SetSelectionAsync([library.Items.First(i => i.Id == item.Id)]);
        Assert.Equal("Inaccessible — access denied", Assert.Single(library.Locations).AvailabilityText);
    }

    [Fact]
    public async Task Another_device_at_the_path_offers_confirmation_and_relocation_needs_it()
    {
        var (host, storage, root, source) = await CreateAsync();
        using var _h = host;
        var real = await storage.RealProbeAsync(root);
        storage.Override = _ => ScriptedStorageInspector.OtherDevice(real);
        await host.Get<SourceStorageService>().CheckAsync(source.Id, false, Ct);
        var vm = host.Get<SourcesViewModel>();
        await vm.LoadAsync();
        vm.Selected = vm.Sources[0];

        Assert.Equal("Different drive or folder at this path", vm.Selected.StateText);
        Assert.True(vm.CanConfirmIdentity);
        Assert.Contains("Nothing was scanned", vm.SelectedAttention, StringComparison.Ordinal);

        var check = await vm.PrepareRelocationAsync(root);
        Assert.NotNull(check);
        Assert.True(check.NeedsConfirmation);
        Assert.Equal("it is on a different drive", vm.MatchReason(check.Match));

        await vm.RelocateSelectedAsync(root, confirmed: true);
        Assert.Contains("storage at its registered path", vm.Message, StringComparison.Ordinal);

        Assert.Equal(SourceState.Available, (await host.Get<ISourceService>().GetAsync(source.Id, Ct))!.State);
    }

    [Fact]
    public async Task Check_now_reports_a_reconnected_drive_and_queues_a_scan()
    {
        var (host, storage, _, source) = await CreateAsync();
        using var _h = host;
        storage.Override = _ => ScriptedStorageInspector.Absent();
        await host.Get<SourceStorageService>().CheckAsync(source.Id, false, Ct);
        storage.Override = null;
        var vm = host.Get<SourcesViewModel>();
        await vm.LoadAsync();
        vm.Selected = vm.Sources[0];

        await vm.CheckSelectedAsync();

        Assert.True(vm.HasMessage);
        Assert.Contains("Available", vm.Message, StringComparison.Ordinal);
        Assert.Contains("scan was queued", vm.Message, StringComparison.Ordinal);
        Assert.Equal("Available", vm.Sources[0].StateText);
    }

    [Fact]
    public async Task Removing_a_folder_with_items_moves_them_to_trash_and_hides_the_folder()
    {
        var (host, _, root, source) = await CreateAsync();
        using var _h = host;
        var vm = host.Get<SourcesViewModel>();
        await vm.LoadAsync();
        vm.Selected = vm.Sources[0];
        Assert.True(vm.Selected.HasItems);

        var preview = await vm.PreviewRemovalAsync(source.Id);
        Assert.Equal(2, preview.ItemsToTrash);
        await vm.RemoveSelectedWithItemsAsync();

        Assert.Empty(vm.Sources);
        Assert.Contains("move to Trash", vm.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "a.txt")));
    }

    [Fact]
    public async Task Turkish_texts_are_used_for_states_types_and_reasons()
    {
        var (host, storage, root, source) = await CreateAsync("tr-TR");
        using var _h = host;
        storage.Override = _ => ScriptedStorageInspector.Unreachable();
        await host.Get<SourceStorageService>().CheckAsync(source.Id, false, Ct);
        var vm = host.Get<SourcesViewModel>();

        await vm.LoadAsync();

        var row = Assert.Single(vm.Sources);
        Assert.Equal("Ağ paylaşımına ulaşılamıyor", row.StateText);
        Assert.Equal("Ağ paylaşımı", row.ClassText);
        Assert.Contains("10 dakikada", row.AttentionText, StringComparison.Ordinal);
        _ = root;
    }
}
