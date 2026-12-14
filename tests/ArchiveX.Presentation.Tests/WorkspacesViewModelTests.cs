using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Settings;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 20 completion (ADR-169): a workspace only arranges the window. With power tools off, or with no workspace in use, the window
/// opens on the Dashboard with every section shown, exactly as before. The Dashboard and Settings can never be hidden.
/// </summary>
public sealed class WorkspacesViewModelTests : IDisposable
{
    private readonly MemorySettingsStore _store = new();
    private readonly SettingsService _settings;
    private readonly RecordingAnnouncer _announcer = new();

    public WorkspacesViewModelTests() => _settings = new SettingsService(_store, NullLogger<SettingsService>.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _settings.Dispose();

    private async Task<WorkspacesViewModel> CreateAsync(bool powerTools = true, string language = "en-US")
    {
        await _settings.UpdateAsync(s => s with { AdvancedFeaturesEnabled = powerTools }, Ct);
        return new WorkspacesViewModel(_settings, new ResourceFileLocalizer(language), _announcer, NullLogger<WorkspacesViewModel>.Instance);
    }

    private static void Hide(WorkspacesViewModel vm, params string[] keys)
    {
        foreach (var s in vm.Sections)
        {
            s.IsHidden = keys.Contains(s.Key);
        }
    }

    private static int Start(WorkspacesViewModel vm, string key) => vm.StartPages.Select(s => s.Key).ToList().IndexOf(key);

    [Fact]
    public async Task With_no_workspace_the_window_is_the_standard_one()
    {
        _ = await CreateAsync();

        var layout = WorkspaceLayout.Resolve(_settings.Current);
        Assert.Same(WorkspaceLayout.Default, layout);
        Assert.Equal(NavigationKeys.Dashboard, layout.StartPage);
        Assert.Empty(layout.HiddenSections);
    }

    [Fact]
    public async Task Saving_stores_the_choice_without_switching_to_it_and_using_it_arranges_the_window()
    {
        var vm = await CreateAsync();
        vm.ResetEditor();
        vm.NewName = "Fotoğraf ayıklama";
        vm.NewStartPageIndex = Start(vm, NavigationKeys.Duplicates);
        vm.NewLayoutIndex = 2;
        Hide(vm, NavigationKeys.Plugins, NavigationKeys.DeviceSync);

        Assert.True(await vm.SaveAsync());
        Assert.Equal("Workspace saved: Fotoğraf ayıklama", vm.Message);
        Assert.Null(_settings.Current.ActiveWorkspaceId);
        Assert.Same(WorkspaceLayout.Default, WorkspaceLayout.Resolve(_settings.Current));
        Assert.True(_store.Saves > 0);

        var row = Assert.Single(vm.Workspaces);
        Assert.Equal("Opens on Duplicates; 2 section(s) hidden", row.Summary);
        await vm.ApplyAsync(row);

        var layout = WorkspaceLayout.Resolve(_settings.Current);
        Assert.Equal(NavigationKeys.Duplicates, layout.StartPage);
        Assert.True(layout.IsHidden(NavigationKeys.Plugins));
        Assert.True(layout.IsHidden(NavigationKeys.DeviceSync));
        Assert.False(layout.IsHidden(NavigationKeys.AllFiles));
        Assert.Equal(LibraryLayout.Grid, _settings.Current.LibraryLayout);
        Assert.Equal("In use: Fotoğraf ayıklama", vm.ActiveText);
        Assert.True(vm.IsWorkspaceActive);
        Assert.False(Assert.Single(vm.Workspaces).CanApply);
        Assert.Contains(_announcer.Said, a => a.Text == "Now using: Fotoğraf ayıklama");
    }

    [Fact]
    public async Task Switching_back_to_the_standard_arrangement_shows_everything_again()
    {
        var vm = await CreateAsync();
        vm.ResetEditor();
        vm.NewName = "Sade";
        Hide(vm, NavigationKeys.Automation, NavigationKeys.Plugins, NavigationKeys.Diagnostics);
        Assert.True(await vm.SaveAsync());
        await vm.ApplyAsync(vm.Workspaces[0]);
        Assert.Equal(3, WorkspaceLayout.Resolve(_settings.Current).HiddenSections.Count);

        await vm.ApplyAsync(null);

        Assert.Same(WorkspaceLayout.Default, WorkspaceLayout.Resolve(_settings.Current));
        Assert.Equal("In use: Standard arrangement", vm.ActiveText);
        Assert.Single(vm.Workspaces); // still saved
    }

    [Fact]
    public async Task Turning_power_tools_off_restores_the_standard_window_but_keeps_the_workspace()
    {
        var vm = await CreateAsync();
        vm.ResetEditor();
        vm.NewName = "Arşiv";
        vm.NewStartPageIndex = Start(vm, NavigationKeys.Managed);
        Assert.True(await vm.SaveAsync());
        await vm.ApplyAsync(vm.Workspaces[0]);

        await _settings.UpdateAsync(s => s with { AdvancedFeaturesEnabled = false }, Ct);

        Assert.Same(WorkspaceLayout.Default, WorkspaceLayout.Resolve(_settings.Current));
        Assert.NotNull(_settings.Current.ActiveWorkspaceId);
        await _settings.UpdateAsync(s => s with { AdvancedFeaturesEnabled = true }, Ct);
        Assert.Equal(NavigationKeys.Managed, WorkspaceLayout.Resolve(_settings.Current).StartPage);
    }

    [Fact]
    public async Task The_dashboard_and_settings_can_never_be_hidden_and_unknown_keys_are_ignored()
    {
        var vm = await CreateAsync();
        Assert.DoesNotContain(vm.Sections, s => s.Key is NavigationKeys.Dashboard or NavigationKeys.Settings);

        var hand = new WorkspaceDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Elle düzenlenmiş",
            StartPage = "NoSuchPage",
            HiddenSections = [NavigationKeys.Dashboard, NavigationKeys.Settings, "NoSuchPage", NavigationKeys.Tags],
        };
        await _settings.UpdateAsync(s => s with { Workspaces = [hand], ActiveWorkspaceId = hand.Id }, Ct);

        var layout = WorkspaceLayout.Resolve(_settings.Current);
        Assert.Equal(NavigationKeys.Dashboard, layout.StartPage);
        Assert.Equal([NavigationKeys.Tags], layout.HiddenSections);
    }

    [Fact]
    public async Task The_editor_explains_why_a_workspace_cannot_be_saved()
    {
        var vm = await CreateAsync(language: "tr-TR");
        vm.ResetEditor();

        Assert.False(await vm.SaveAsync());
        Assert.Equal("Çalışma alanına bir ad verin.", vm.Validation);

        vm.NewName = "Etiketler";
        vm.NewStartPageIndex = Start(vm, NavigationKeys.Tags);
        Hide(vm, NavigationKeys.Tags);
        Assert.False(vm.Validate());
        Assert.Equal("Çalışma alanının açıldığı sayfa aynı zamanda gizlenemez.", vm.Validation);

        Hide(vm);
        Assert.True(await vm.SaveAsync());
        vm.ResetEditor();
        vm.NewName = "etiketler"; // same name in another case
        Assert.False(vm.Validate());
        Assert.Equal("Bu ad zaten kullanılıyor ya da çok uzun.", vm.Validation);
        Assert.Equal("Etiketler sayfasında açılır; 0 bölüm gizli", Assert.Single(vm.Workspaces).Summary);
    }

    [Fact]
    public async Task The_editor_starts_from_the_arrangement_in_use_and_deleting_the_active_workspace_restores_the_standard_one()
    {
        var vm = await CreateAsync();
        vm.ResetEditor();
        vm.NewName = "Bir";
        vm.NewStartPageIndex = Start(vm, NavigationKeys.Recent);
        Hide(vm, NavigationKeys.Trash);
        Assert.True(await vm.SaveAsync());
        await vm.ApplyAsync(vm.Workspaces[0]);

        vm.ResetEditor();
        Assert.Equal(string.Empty, vm.NewName);
        Assert.Equal(Start(vm, NavigationKeys.Recent), vm.NewStartPageIndex);
        Assert.True(vm.Sections.Single(s => s.Key == NavigationKeys.Trash).IsHidden);

        await vm.DeleteAsync(vm.Workspaces[0]);

        Assert.Empty(vm.Workspaces);
        Assert.Null(_settings.Current.ActiveWorkspaceId);
        Assert.Same(WorkspaceLayout.Default, WorkspaceLayout.Resolve(_settings.Current));
        Assert.Equal("Workspace deleted: Bir", vm.Message);
    }

    [Fact]
    public async Task At_most_ten_workspaces_can_be_saved()
    {
        var vm = await CreateAsync();
        for (var i = 1; i <= WorkspaceRules.MaxWorkspaces; i++)
        {
            vm.ResetEditor();
            vm.NewName = $"Alan {i}";
            Assert.True(await vm.SaveAsync());
        }

        Assert.False(vm.CanAddWorkspace);
        vm.ResetEditor();
        vm.NewName = "Bir fazla";
        Assert.False(await vm.SaveAsync());
        Assert.Equal("At most 10 workspaces can be saved. Delete one first.", vm.Validation);
    }

    [Fact]
    public void The_pane_order_matches_the_navigation_keys()
    {
        var keys = typeof(NavigationKeys).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToHashSet();
        keys.Remove(NavigationKeys.Settings);

        Assert.Equal(keys.Order(), NavigationKeys.PaneOrder.Order());
        Assert.Equal(NavigationKeys.PaneOrder.Count, NavigationKeys.PaneOrder.Distinct().Count());
    }

    private sealed class MemorySettingsStore : ISettingsStore
    {
        private AppSettings _saved = new();

        public int Saves { get; private set; }

        public AppSettings Load() => _saved;

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            _saved = settings;
            Saves++;
            return Task.CompletedTask;
        }
    }
}
