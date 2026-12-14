using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Check #2 (CHECK2-033): a backup taken while an approved file operation was still waiting to run must not, once restored, run that
/// operation by itself. It waits for the user (Interrupted: Resume or Roll back); other waiting jobs are unaffected.
/// </summary>
public class RestoreHoldsFileOperationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_approved_file_operation_in_a_restored_backup_waits_for_the_user()
    {
        var dir = new TestDirectory();
        Guid fileOperationJob, otherJob;
        AppPathsSnapshot paths;
        {
            var lib = await CreateAsync(dir, start: false); // the scheduler is not running: the jobs stay Pending, as in a backup taken then
            var scheduler = lib.Get<IJobScheduler>();
            fileOperationJob = (await scheduler.EnqueueAsync(FileOperationJobs.Execute(Guid.NewGuid(), [], "Copy of 1 file(s)"), Ct)).Job.Id;
            otherJob = (await scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.Maintenance, incremental: true), Ct)).Job.Id;
            var health = lib.Get<IDatabaseHealth>();
            var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
            await health.ScheduleRestoreAsync(await health.ValidateBackupAsync(backup.Path, Ct), Ct);
            paths = new AppPathsSnapshot(lib.Paths);
            lib.CloseKeepingFiles();
            var outcome = DatabaseRestorer.ApplyPendingRestore(lib.Paths, TestLibrary.Start.AddHours(1), NullLogger.Instance)!;
            Assert.True(outcome.Succeeded, outcome.Message);
        }

        using var restored = await CreateAsync(dir, start: false);
        var store = restored.Get<IJobStore>();
        var held = (await store.GetAsync(fileOperationJob, Ct))!;
        Assert.Equal(JobState.Interrupted, held.State);
        Assert.Contains("Restored from a backup", held.Error, StringComparison.Ordinal);
        Assert.Equal(JobState.Pending, (await store.GetAsync(otherJob, Ct))!.State);
        Assert.Equal((true, 0L), BackupRestoreTests.Health(paths.DatabaseFile)); // integrity_check ok, no foreign key problems

        // Starting the scheduler does not resume it: file operations wait for the user's decision (Resume or Roll back).
        await restored.Get<JobScheduler>().StartAsync(Ct);
        Assert.Equal(JobState.Interrupted, (await store.GetAsync(fileOperationJob, Ct))!.State);
        await restored.Get<JobScheduler>().StopAsync(Ct);
    }

    // Final re-audit §4 (CHECK2-033 residual): imports, automation runs/reverts and plugin classifications in a restored backup must not
    // start by themselves either; maintenance jobs (vault verification) are unaffected.
    [Fact]
    public async Task Imports_automation_and_plugin_jobs_in_a_restored_backup_do_not_start_by_themselves()
    {
        var dir = new TestDirectory();
        var ids = new Dictionary<JobKind, Guid>();
        Guid otherJob;
        {
            var lib = await CreateAsync(dir, start: false);
            var scheduler = lib.Get<IJobScheduler>();
            foreach (var kind in new[] { JobKind.ManagedImport, JobKind.AutomationRun, JobKind.AutomationRevert, JobKind.PluginClassification })
            {
                ids[kind] = (await scheduler.EnqueueAsync(new JobRequest(kind, JobPriority.User) { PayloadJson = "{}", Subject = kind.ToString() }, Ct)).Job.Id;
            }

            otherJob = (await scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.Maintenance, incremental: true), Ct)).Job.Id;
            var health = lib.Get<IDatabaseHealth>();
            var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
            await health.ScheduleRestoreAsync(await health.ValidateBackupAsync(backup.Path, Ct), Ct);
            lib.CloseKeepingFiles();
            Assert.True(DatabaseRestorer.ApplyPendingRestore(lib.Paths, TestLibrary.Start.AddHours(1), NullLogger.Instance)!.Succeeded);
        }

        using var restored = await CreateAsync(dir, start: false);
        var store = restored.Get<IJobStore>();
        Assert.Equal(JobState.Paused, (await store.GetAsync(ids[JobKind.ManagedImport], Ct))!.State);
        Assert.Equal(JobState.Paused, (await store.GetAsync(ids[JobKind.AutomationRun], Ct))!.State);
        Assert.Equal(JobState.Paused, (await store.GetAsync(ids[JobKind.AutomationRevert], Ct))!.State);
        Assert.Equal(JobState.Cancelled, (await store.GetAsync(ids[JobKind.PluginClassification], Ct))!.State);
        Assert.Equal(JobState.Pending, (await store.GetAsync(otherJob, Ct))!.State);
    }

    // Check #2 safety re-audit (round 4, 033 residual): a pending vault restore and a pending folder removal in a restored backup still
    // started by themselves. Both are decisions of the backup's moment: they now wait for the user like the other held jobs.
    private static async Task<(TestDirectory Dir, Guid Restore, Guid Removal, Guid Source, Guid Other, string DatabaseFile)> RestoredWithPendingRemovalAsync()
    {
        var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false); // the scheduler is not running: the jobs stay Pending, as in a backup taken then
        var root = lib.Directory.Combine("Klasör");
        HybridFixture.WriteFile(Path.Combine(root, "rapor.pdf"), 1000, 1);
        HybridFixture.WriteFile(Path.Combine(root, "Fotoğraflar", "tatil.jpg"), 2000, 2);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        Assert.Equal(2, (await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct)).Added);
        var removal = (await lib.Get<SourceStorageService>().RemoveWithItemsAsync(source.Id, Ct)).Job.Id;
        var copies = lib.Directory.Combine("kopyalar");
        Directory.CreateDirectory(copies);
        var scheduler = lib.Get<IJobScheduler>();
        var restore = (await scheduler.EnqueueAsync(JobRequests.RestoreBlobs(copies), Ct)).Job.Id;
        var other = (await scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.Maintenance, incremental: true), Ct)).Job.Id;
        var health = lib.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        await health.ScheduleRestoreAsync(await health.ValidateBackupAsync(backup.Path, Ct), Ct);
        var databaseFile = lib.Paths.DatabaseFile;
        lib.CloseKeepingFiles();
        var outcome = DatabaseRestorer.ApplyPendingRestore(lib.Paths, TestLibrary.Start.AddHours(1), NullLogger.Instance)!;
        Assert.True(outcome.Succeeded, outcome.Message);
        return (dir, restore, removal, source.Id, other, databaseFile);
    }

    private static async Task<IReadOnlyList<Domain.Library.LibraryItem>> ItemsAsync(TestLibrary lib, bool trashed) =>
        (await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 100, Trashed = trashed }, Ct)).Items;

    [Fact]
    public async Task A_pending_vault_restore_and_folder_removal_in_a_restored_backup_wait_for_the_user()
    {
        var (dir, restoreJob, removalJob, sourceId, otherJob, databaseFile) = await RestoredWithPendingRemovalAsync();

        using var restored = await CreateAsync(dir, start: false);
        var store = restored.Get<IJobStore>();
        var restore = (await store.GetAsync(restoreJob, Ct))!;
        var removal = (await store.GetAsync(removalJob, Ct))!;
        Assert.Equal(JobState.Interrupted, restore.State); // Resume or discard on the Recovery page (it cannot pause)
        Assert.Contains("Restored from a backup", restore.Error, StringComparison.Ordinal);
        Assert.Equal(JobState.Paused, removal.State);
        Assert.Contains("Restored from a backup", removal.Error, StringComparison.Ordinal);
        Assert.Equal((true, 0L), BackupRestoreTests.Health(databaseFile));

        // The scheduler runs (the maintenance job completes), but neither held job starts.
        var scheduler = restored.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(otherJob, TimeSpan.FromMinutes(1))).State);
        Assert.Equal(JobState.Interrupted, (await store.GetAsync(restoreJob, Ct))!.State);
        Assert.Equal(JobState.Paused, (await store.GetAsync(removalJob, Ct))!.State);

        // While held, the catalog is as the backup left it: the folder is marked removed, none of its items was moved to Trash.
        Assert.Equal(2, (await ItemsAsync(restored, trashed: false)).Count);
        Assert.Empty(await ItemsAsync(restored, trashed: true));
        Assert.Equal(Domain.Library.SourceState.Removed, (await restored.Get<ISourceService>().GetAsync(sourceId, Ct))!.State);

        // The user decides to go on: Resume finishes the removal (items to Trash, restorable from there).
        Assert.True(await scheduler.ResumeAsync(removalJob, Ct));
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(removalJob, TimeSpan.FromMinutes(1))).State);
        Assert.Equal(2, (await ItemsAsync(restored, trashed: true)).Count);
        await scheduler.StopAsync(Ct);
    }

    // The other decision: the user adds the folder again (keeps it). The held removal, resumed or left, then has nothing to do and must
    // neither fail nor move anything to Trash.
    [Fact]
    public async Task A_held_folder_removal_is_harmless_once_the_folder_was_added_again()
    {
        var (dir, _, removalJob, sourceId, _, _) = await RestoredWithPendingRemovalAsync();

        using var restored = await CreateAsync(dir, start: false);
        var root = restored.Directory.Combine("Klasör");
        var back = await restored.Get<ISourceService>().RegisterAsync(root, null, Ct); // adding it again brings the folder back
        Assert.Equal(sourceId, back.Id);
        var scheduler = restored.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        Assert.True(await scheduler.ResumeAsync(removalJob, Ct));
        var done = await scheduler.WaitAsync(removalJob, TimeSpan.FromMinutes(1));

        Assert.Equal(JobState.Completed, done.State);
        Assert.Empty(await ItemsAsync(restored, trashed: true));
        Assert.Equal(2, (await ItemsAsync(restored, trashed: false)).Count);
        Assert.NotEqual(Domain.Library.SourceState.Removed, (await restored.Get<ISourceService>().GetAsync(sourceId, Ct))!.State);
        await scheduler.StopAsync(Ct);
    }

    private sealed record AppPathsSnapshot(string DatabaseFile)
    {
        public AppPathsSnapshot(Application.Abstractions.IAppPaths paths)
            : this(paths.DatabaseFile)
        {
        }
    }
}
