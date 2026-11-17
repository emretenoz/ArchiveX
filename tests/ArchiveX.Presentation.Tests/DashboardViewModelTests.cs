using ArchiveX.App.ViewModels;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Settings;
using ArchiveX.Domain.Integrity;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>Phase 11 Dashboard: every line comes from a recorded fact; the first-run card can be hidden for good.</summary>
public class DashboardViewModelTests
{
    [Fact]
    public async Task An_empty_library_shows_the_get_started_card_and_honest_empty_facts()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = host.Get<DashboardViewModel>();

        await vm.LoadAsync();

        Assert.True(vm.IsLibraryReady);
        Assert.True(vm.ShowGettingStarted);
        Assert.Equal("0", vm.ItemCount);
        Assert.Equal(host.Localizer.Text("Dashboard_JobsIdle"), vm.JobsText);
        Assert.Equal(host.Localizer.Text("Dashboard_BackupNone"), vm.BackupText);
        Assert.True(vm.HasNoBackup);
        Assert.Equal(host.Localizer.Text("Dashboard_IntegrityOk"), vm.IntegrityText);
        Assert.Equal(host.Localizer.Text("Dashboard_DatabaseNeverChecked"), vm.DatabaseCheckText);
        Assert.Equal(HealthStatus.NotChecked, vm.IntegrityStatus);
    }

    [Fact]
    public async Task A_verified_backup_and_a_database_check_are_reported_with_their_time()
    {
        using var host = await PresentationHost.CreateAsync();
        await host.Library.AddReferencedAsync("a.jpg");
        var health = host.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", TestContext.Current.CancellationToken);
        Assert.True(backup.IsRestorable);
        await health.CheckAsync(DatabaseCheckLevel.Quick, cancellationToken: TestContext.Current.CancellationToken);
        var vm = host.Get<DashboardViewModel>();

        await vm.LoadAsync();

        Assert.False(vm.HasNoBackup);
        Assert.StartsWith(host.Localizer.Format("Dashboard_BackupLatest", string.Empty).TrimEnd(), vm.BackupText, StringComparison.Ordinal);
        Assert.Equal(HealthStatus.Healthy, vm.IntegrityStatus);
        Assert.Contains(host.Localizer.Text("Health_Healthy"), vm.DatabaseCheckText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hiding_the_get_started_card_is_remembered()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = host.Get<DashboardViewModel>();
        await vm.LoadAsync();

        await vm.HideGettingStartedAsync();

        Assert.False(vm.ShowGettingStarted);
        Assert.False(host.Get<ISettingsService>().Current.ShowGettingStarted);
        var again = host.Get<DashboardViewModel>();
        await again.LoadAsync();
        Assert.False(again.ShowGettingStarted);
    }
}
