using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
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

    private sealed record AppPathsSnapshot(string DatabaseFile)
    {
        public AppPathsSnapshot(Application.Abstractions.IAppPaths paths)
            : this(paths.DatabaseFile)
        {
        }
    }
}
