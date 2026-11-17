using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Persistence;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Recovery;

/// <summary>Recovery page decisions: AUD-012 (cancel that did not take effect), AUD-026 (disk reads off the UI thread), backups.</summary>
public class RecoveryViewModelTests
{
    private static async Task<RecoveryViewModel> ScheduleRestoreAsync(PresentationHost host)
    {
        await host.Library.AddReferencedAsync("photo.jpg");
        var vm = host.Get<RecoveryViewModel>();
        await vm.LoadAsync();
        await vm.CreateBackupAsync();
        var row = Assert.Single(vm.Backups);
        var validation = await vm.ValidateAsync(row);
        Assert.NotNull(validation);
        await vm.ScheduleRestoreAsync(validation);
        Assert.True(vm.HasScheduledRestore);
        return vm;
    }

    [Fact]
    public async Task A_cancel_that_did_not_remove_the_marker_is_reported_as_failed()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Intercept<IDatabaseHealth>((m, args, inner) =>
            m.Name == nameof(IDatabaseHealth.CancelScheduledRestore) ? false : inner()));
        var vm = await ScheduleRestoreAsync(host);

        await vm.CancelScheduledRestoreAsync();

        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Text("Recovery_RestoreCancelFailed"), vm.Message);
        Assert.True(vm.HasScheduledRestore); // it would still run at the next start, and the page says so
    }

    [Fact]
    public async Task A_cancel_that_removed_the_marker_is_reported_as_cancelled()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = await ScheduleRestoreAsync(host);

        await vm.CancelScheduledRestoreAsync();

        Assert.Equal(NoticeSeverity.Informational, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Text("Recovery_RestoreCancelled"), vm.Message);
        Assert.False(vm.HasScheduledRestore);
        Assert.Null(host.Get<IDatabaseHealth>().GetScheduledRestore());
    }

    [Fact]
    public async Task Backup_inventory_and_restore_markers_are_read_off_the_calling_thread()
    {
        var callers = new List<int>();
        using var host = await PresentationHost.CreateAsync(s => s.Intercept<IDatabaseHealth>((m, args, inner) =>
        {
            if (m.Name is nameof(IDatabaseHealth.ListBackups) or nameof(IDatabaseHealth.GetScheduledRestore) or nameof(IDatabaseHealth.GetLastRestoreOutcome))
            {
                lock (callers)
                {
                    callers.Add(Environment.CurrentManagedThreadId);
                }
            }

            return inner();
        }));
        var vm = host.Get<RecoveryViewModel>();

        // A single-threaded context stands in for the UI thread: work that stays on it shows up with its thread id.
        var uiThread = await SingleThreadContext.RunAsync(vm.LoadAsync);

        Assert.NotEmpty(callers);
        Assert.DoesNotContain(uiThread.ThreadId, callers);
    }

    [Fact]
    public async Task A_second_backup_request_while_one_is_running_is_ignored()
    {
        using var host = await PresentationHost.CreateAsync();
        await host.Library.AddReferencedAsync("a.jpg");
        var vm = host.Get<RecoveryViewModel>();

        var first = vm.CreateBackupAsync();
        var second = vm.CreateBackupAsync();
        await Task.WhenAll(first, second);

        Assert.Single(host.Get<IDatabaseHealth>().ListBackups());
        Assert.Equal(NoticeSeverity.Success, vm.MessageSeverity);
        Assert.False(vm.IsBackingUp);
    }

    [Fact]
    public async Task Restore_description_says_that_file_content_is_not_part_of_a_database_backup()
    {
        using var host = await PresentationHost.CreateAsync();
        await host.Library.AddReferencedAsync("a.jpg");
        var vm = host.Get<RecoveryViewModel>();
        await vm.CreateBackupAsync();
        var row = Assert.Single(vm.Backups);

        var preview = await vm.PreviewRestoreAsync(row);
        Assert.NotNull(preview);
        var text = vm.DescribeRestore(row, preview);

        Assert.Contains(host.Localizer.Text("Recovery_RestoreScope"), text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_disk_full_backup_failure_is_reported_and_leaves_no_backup()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Fail<IDatabaseHealth>(m =>
            m.Name == nameof(IDatabaseHealth.CreateVerifiedBackupAsync) ? Faults.DiskFull() : null));
        var vm = host.Get<RecoveryViewModel>();

        await vm.CreateBackupAsync();

        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal(host.Localizer.Format("Recovery_BackupFailed", host.Localizer.Text("Error_DiskFull")), vm.Message);
        Assert.Empty(vm.Backups);
        Assert.False(vm.IsBackingUp);
    }
}
