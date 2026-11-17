using ArchiveX.App.Navigation;
using ArchiveX.App.ViewModels;
using ArchiveX.Presentation.Tests.Library;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 11 acceptance criterion "no database call on the UI thread", enforced by instrumentation: every SQLite connection the
/// library opens reports itself through <c>UiThreadGuard</c>; here the view models run on a UI-like single thread (every
/// continuation returns to it, as with the WinUI dispatcher) and no connection may be opened on that thread.
/// </summary>
public class UiThreadDisciplineTests
{
    private static async Task AssertNoDatabaseCallOnUiThreadAsync(Func<Task> work)
    {
        var uiThread = await SingleThreadContext.RunAsync(work);
        var violations = ModuleSetup.Violations.Where(v => v.Token == uiThread.Token).Select(v => v.Violation).ToList();
        Assert.True(violations.Count == 0, "Database opened on the UI thread:" + Environment.NewLine + string.Join(Environment.NewLine + "----" + Environment.NewLine, violations.Select(v => v.StackTrace)));
    }

    [Fact]
    public async Task Library_browsing_searching_selecting_and_organizing_stay_off_the_UI_thread()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "alpha.jpg", "beta.png", "gamma.txt");

        await AssertNoDatabaseCallOnUiThreadAsync(async () =>
        {
            var vm = host.Get<LibraryViewModel>();
            await vm.InitializeAsync(LibraryScope.FromParameter(NavigationKeys.AllFiles));
            vm.SearchText = "alpha";
            await vm.SearchNowAsync();
            await vm.SetSelectionAsync(vm.Items.ToList());
            await vm.SetFavoriteAsync(true);
            await vm.CreateAndAssignTagAsync("Tag", null);
            await vm.CreateCollectionAndAddAsync("Collection");
            var target = vm.ManualCollections[0].Id!.Value;
            if (await vm.PlanCollectionDropAsync(target, vm.BeginItemDrag(vm.Items.ToList())) is { } drop)
            {
                await vm.DropOnCollectionAsync(drop);
            }
            vm.SearchText = string.Empty;
            await vm.SearchNowAsync();
            await vm.Items.EnsureLoadedAsync(2);
        });
    }

    [Fact]
    public async Task Every_page_load_stays_off_the_UI_thread()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "a.jpg");

        await AssertNoDatabaseCallOnUiThreadAsync(async () =>
        {
            await host.Get<DashboardViewModel>().LoadAsync();
            await host.Get<SourcesViewModel>().LoadAsync();
            await host.Get<CollectionsViewModel>().LoadAsync();
            await host.Get<TagsViewModel>().LoadAsync();
            await host.Get<BackgroundTasksViewModel>().LoadAsync();
            await host.Get<IntegrityViewModel>().LoadAsync();
            await host.Get<DuplicatesViewModel>().LoadAsync();
            await host.Get<ActivityViewModel>().LoadAsync();
            await host.Get<RecoveryViewModel>().LoadAsync();
            await host.Get<DiagnosticsViewModel>().LoadAsync();
            var settings = host.Get<SettingsViewModel>();
            await settings.LoadVaultAsync();
            await settings.LoadCacheUsageAsync();
        });
    }

    [Fact]
    public async Task Creating_and_listing_backups_stays_off_the_UI_thread()
    {
        using var host = await PresentationHost.CreateAsync();
        await LibraryViewModelTests.AddItemsAsync(host, "a.jpg");

        await AssertNoDatabaseCallOnUiThreadAsync(async () =>
        {
            var vm = host.Get<RecoveryViewModel>();
            await vm.LoadAsync();
            await vm.CreateBackupAsync();
            var row = Assert.Single(vm.Backups);
            await vm.ValidateAsync(row);
            await vm.PreviewRestoreAsync(row);
            vm.RetentionIndex = 1;
            await vm.CheckStorageAsync();
        });
    }

    [Fact]
    public async Task The_guard_itself_sees_a_database_call_made_on_the_UI_thread()
    {
        // Guards the guard: a synchronous call on the test UI thread must be reported.
        using var host = await PresentationHost.CreateAsync();
        var uiThread = await SingleThreadContext.RunAsync(() =>
        {
            using var connection = host.Library.Connections.Open();
            return Task.CompletedTask;
        });

        Assert.Contains(ModuleSetup.Violations, v => v.Token == uiThread.Token && v.Violation.Operation == "database connection");
    }
}
