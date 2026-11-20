using ArchiveX.Application.Automation;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Automation;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Reliability;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Automation.AutomationKit;

namespace ArchiveX.Integration.Tests.Automation;

/// <summary>
/// Criterion 6: an interrupted run resumes or reports without applying an action twice. Failures are injected at every commit
/// point of a run and of an undo, in-process (provider torn down without a graceful stop = forced termination) and with real
/// process kills of ArchiveX.CrashHelper.
/// </summary>
public class AutomationRecoveryTests
{
    private const int Items = 1_700; // four batches of 500 (the last partial) plus the closing empty read

    private static async Task<(AutomationKit Kit, AutomationRule Rule, Guid Tag)> SeedAsync(bool start = true)
    {
        var kit = await CreateAsync(start: start);
        await kit.AddItemsAsync(Items, i => $"k{i:D5}.txt");
        var tag = await kit.Library.Tags.CreateAsync("Kurtarma", null, Ct);
        var rule = await kit.RuleAsync("r", Ext("txt"), actions: [new AutomationAction(AutomationActionKind.AddTag, tag.Id), new AutomationAction(AutomationActionKind.SetFavorite)]);
        return (kit, rule, tag.Id);
    }

    /// <summary>The catalog and the journal agree, every item was changed exactly once, nothing more.</summary>
    private static async Task AssertExactlyOnceAsync(AutomationKit kit, Guid runId)
    {
        var run = (await kit.Store.GetRunAsync(runId, Ct))!;
        Assert.Equal(AutomationRunState.Completed, run.State);
        Assert.Equal(Items * 2, run.Changes);
        Assert.Equal(Items, run.ItemsMatched);
        Assert.Equal(0, run.Satisfied); // a re-planned committed batch would show up as "satisfied"
        Assert.Equal(Items, kit.Scalar("SELECT count(*) FROM ItemTags"));
        Assert.Equal(Items, kit.Scalar("SELECT count(*) FROM LibraryItems WHERE is_favorite = 1"));
        Assert.Equal(Items * 2, kit.Scalar($"SELECT count(*) FROM AutomationChanges WHERE run_id = '{runId:D}' AND state = 1"));
        Assert.Equal(Items * 2, kit.Scalar($"SELECT count(DISTINCT item_id || action) FROM AutomationChanges WHERE run_id = '{runId:D}'"));
        Assert.Equal(1, kit.Scalar("SELECT count(*) FROM AutomationRuns"));
    }

    private static async Task<AutomationRun> WaitForRunAsync(AutomationKit kit, Guid runId)
    {
        await JobTestKit.WaitUntilAsync(async () => (await kit.Store.GetRunAsync(runId, Ct))!.IsFinished, TimeSpan.FromMinutes(2));
        return (await kit.Store.GetRunAsync(runId, Ct))!;
    }

    [Theory]
    [InlineData("after-batch")]
    [InlineData("before-commit")]
    [InlineData("after-last-batch")]
    public async Task A_run_killed_at_a_commit_point_resumes_without_applying_anything_twice(string point)
    {
        var (kit, rule, _) = await SeedAsync();
        await using var _ = kit;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        Task Block()
        {
            reached.TrySetResult();
            return never.Task; // the "process" stops here: nothing after this point runs or is recorded
        }

        if (point == "before-commit")
        {
            kit.RunHandler.BeforeBatchCommit = (_, n) => n == 2 ? Block() : Task.CompletedTask;
        }
        else
        {
            var at = point == "after-batch" ? 2 : 4; // 1,700 items: batches of 500, 500, 500 and the last 200
            kit.RunHandler.AfterBatchCommitted = (_, n) => n == at ? Block() : Task.CompletedTask;
        }

        var start = await kit.Service.RunAsync([rule.Id], null, Ct);
        await reached.Task.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        var atCrash = (await kit.Store.GetRunAsync(start.Run!.Id, Ct))!;
        Assert.Equal(AutomationRunState.Running, atCrash.State);

        await kit.CrashAndReopenAsync();
        var job = await kit.Scheduler.WaitAsync(start.Job!.Id, TimeSpan.FromMinutes(2)); // the job settles after its handler returned
        var run = await WaitForRunAsync(kit, start.Run.Id);

        await AssertExactlyOnceAsync(kit, run.Id);
        Assert.Equal(JobState.Completed, job.State);
        Assert.True(job.Attempt >= 2); // resumed by the job engine after reconciliation
    }

    [Fact]
    public async Task An_undo_killed_midway_resumes_and_finishes_without_toggling()
    {
        var (kit, rule, _) = await SeedAsync();
        await using var _ = kit;
        var before = kit.Snapshot();
        var run = await kit.RunAsync(null, rule.Id);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.RevertHandler.AfterBatchCommitted = (_, n) =>
        {
            if (n != 3)
            {
                return Task.CompletedTask;
            }

            reached.TrySetResult();
            return new TaskCompletionSource().Task;
        };

        var revert = await kit.Service.RevertAsync(run.Id, Ct);
        await reached.Task.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        Assert.Equal(AutomationRevertState.Reverting, (await kit.Store.GetRunAsync(run.Id, Ct))!.RevertState);

        await kit.CrashAndReopenAsync();
        var job = await kit.Scheduler.WaitAsync(revert.Job.Id, TimeSpan.FromMinutes(2));

        Assert.Equal(JobState.Completed, job.State);
        var final = (await kit.Store.GetRunAsync(run.Id, Ct))!;
        Assert.Equal(AutomationRevertState.Reverted, final.RevertState);
        Assert.Equal(Items * 2, final.Reverted);
        Assert.Equal(0, final.KeptChanged + final.KeptGone); // nothing was undone twice (a second undo would find "changed since")
        Assert.Equal(before, kit.Snapshot());
    }

    [Fact]
    public async Task A_cancelled_run_keeps_its_committed_batches_and_they_can_be_undone()
    {
        var (kit, rule, _) = await SeedAsync();
        await using var _ = kit;
        var before = kit.Snapshot();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        kit.RunHandler.AfterBatchCommitted = async (_, n) =>
        {
            if (n == 2)
            {
                gate.TrySetResult();
                await release.Task;
            }
        };

        var start = await kit.Service.RunAsync([rule.Id], null, Ct);
        await gate.Task.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        Assert.True(await kit.Service.CancelAsync(start.Run!.Id, Ct));
        release.SetResult();
        var job = await kit.Scheduler.WaitAsync(start.Job!.Id);
        await kit.Library.Get<AutomationCoordinator>().IdleAsync();
        await kit.Service.ReconcileRunsAsync(Ct);

        Assert.Equal(JobState.Cancelled, job.State);
        var run = (await kit.Store.GetRunAsync(start.Run.Id, Ct))!;
        Assert.Equal(AutomationRunState.Cancelled, run.State);
        Assert.Equal(1_000 * 2, run.Changes); // two committed batches, nothing of the third
        Assert.True(run.CanRevert);
        var reverted = await kit.RevertAsync(run.Id);
        Assert.Equal(AutomationRevertState.Reverted, reverted.RevertState);
        Assert.Equal(before, kit.Snapshot());
    }

    [Fact]
    public async Task A_database_failure_inside_a_batch_rolls_back_the_changes_with_their_journal()
    {
        var (kit, rule, _) = await SeedAsync();
        await using var _ = kit;

        // A journal insert that fails mid-batch (the 1,300th change, in the second batch): the whole batch transaction, metadata included, rolls back.
        kit.Exec("CREATE TRIGGER fail_journal BEFORE INSERT ON AutomationChanges WHEN NEW.seq = 1300 BEGIN SELECT RAISE(ABORT, 'injected failure'); END");
        var start = await kit.Service.RunAsync([rule.Id], null, Ct);
        await JobTestKit.WaitUntilAsync(async () => (await kit.Library.Get<IJobStore>().GetErrorsAsync(start.Job!.Id, 10, Ct)).Count > 0);
        var partial = (await kit.Store.GetRunAsync(start.Run!.Id, Ct))!;
        Assert.Equal(500 * 2, kit.Scalar("SELECT count(*) FROM AutomationChanges"));
        Assert.Equal(500, kit.Scalar("SELECT count(*) FROM ItemTags")); // only the first batch is in the catalog
        Assert.True(partial.Changes <= 1_000);

        kit.Exec("DROP TRIGGER fail_journal");
        var job = await kit.Scheduler.WaitAsync(start.Job!.Id, TimeSpan.FromMinutes(1));
        if (job.State != JobState.Completed)
        {
            Assert.True(await kit.Scheduler.RetryAsync(job.Id, Ct));
            job = await kit.Scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(1));
        }

        Assert.Equal(JobState.Completed, job.State);
        await AssertExactlyOnceAsync(kit, start.Run.Id);
    }

    [Fact]
    public async Task A_run_whose_job_never_started_is_closed_or_requeued_at_start_up()
    {
        var (kit, rule, _) = await SeedAsync(start: false);
        await using var _ = kit;
        var manual = await kit.Store.CreateRunAsync(new NewAutomationRun(AutomationRunMode.Apply, AutomationTriggerKind.Manual, [rule]), Ct);
        var triggered = await kit.Store.CreateRunAsync(new NewAutomationRun(AutomationRunMode.Apply, AutomationTriggerKind.Scan, [rule])
        {
            TriggerKey = "scan:" + Guid.NewGuid().ToString("D"),
        }, Ct);

        await kit.CrashAndReopenAsync(start: true);
        Assert.Equal(2, await kit.Service.ReconcileRunsAsync(Ct));

        Assert.Equal(AutomationRunState.Cancelled, (await kit.Store.GetRunAsync(manual.Run.Id, Ct))!.State);
        var run = await WaitForRunAsync(kit, triggered.Run.Id);
        Assert.Equal(AutomationRunState.Completed, run.State);
        Assert.Equal(0, await kit.Service.ReconcileRunsAsync(Ct)); // idempotent
    }

    [Fact]
    public async Task A_retried_or_duplicated_job_never_runs_a_finished_run_again()
    {
        var (kit, rule, _) = await SeedAsync();
        await using var _ = kit;
        var run = await kit.RunAsync(null, rule.Id);
        var snapshot = kit.Snapshot();

        var again = await kit.Scheduler.EnqueueAsync(new JobRequest(JobKind.AutomationRun, JobPriority.User)
        {
            PayloadJson = JobJson.Serialize(new AutomationRunPayload(run.Id)),
        }, Ct);
        var job = await kit.Scheduler.WaitAsync(again.Job.Id);

        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(snapshot, kit.Snapshot());
        Assert.Equal(Items * 2, (await kit.Store.GetRunAsync(run.Id, Ct))!.Changes);
    }

    /// <summary>Real process termination (Process.Kill) at each commit point of a run and of an undo.</summary>
    [Theory]
    [InlineData("batch")]
    [InlineData("before-commit")]
    [InlineData("final")]
    [InlineData("revert")]
    public async Task A_killed_process_resumes_the_run_or_undo_exactly_once(string stage)
    {
        using var dir = new TestDirectory();
        var lines = await ProcessKillTests.RunAndKillAsync(dir.Combine("appdata"), "KILL-ME", null, "automation", stage);
        Assert.Contains("KILL-ME", lines);
        Assert.DoesNotContain("ALL-DONE", lines);
        var runId = Guid.Parse(lines.Single(l => l.StartsWith("RUN ", StringComparison.Ordinal))[4..]);

        var library = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null);
        try
        {
            await library.Get<JobScheduler>().StartAsync(Ct);
            var store = library.Get<IAutomationStore>();
            await JobTestKit.WaitUntilAsync(async () =>
            {
                var r = (await store.GetRunAsync(runId, Ct))!;
                return r.IsFinished && (stage != "revert" || r.RevertState == AutomationRevertState.Reverted);
            }, TimeSpan.FromMinutes(2));
            var run = (await store.GetRunAsync(runId, Ct))!;
            using var c = library.Connections.Open();
            long Count(string sql)
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }

            Assert.Equal(AutomationRunState.Completed, run.State);
            Assert.Equal(6_000, run.Changes);
            Assert.Equal(0, run.Satisfied);
            Assert.Equal(6_000, Count("SELECT count(DISTINCT item_id || action) FROM AutomationChanges"));
            if (stage == "revert")
            {
                Assert.Equal(6_000, run.Reverted);
                Assert.Equal(0, run.KeptChanged + run.KeptGone);
                Assert.Equal(0, Count("SELECT count(*) FROM ItemTags"));
                Assert.Equal(0, Count("SELECT count(*) FROM LibraryItems WHERE is_favorite = 1"));
            }
            else
            {
                Assert.Equal(3_000, Count("SELECT count(*) FROM ItemTags"));
                Assert.Equal(3_000, Count("SELECT count(*) FROM LibraryItems WHERE is_favorite = 1"));
            }

            Assert.Equal("ok", (string?)new Func<object?>(() =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA integrity_check";
                return cmd.ExecuteScalar();
            })());
        }
        finally
        {
            await library.Get<JobScheduler>().DisposeAsync();
            library.Dispose();
        }
    }
}
