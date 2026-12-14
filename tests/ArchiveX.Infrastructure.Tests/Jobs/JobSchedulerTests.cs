using System.Diagnostics;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Jobs;

public sealed record CountCheckpoint(int Next);

/// <summary>Scheduler behaviour against a real SQLite library: concurrency, locks, pause/resume, cancel, retry, restart.</summary>
public class JobSchedulerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobTraits Disk(bool canPause = true, ResumePolicy resume = ResumePolicy.Automatic, int attempts = 3) =>
        new(JobResourceClass.Disk) { CanPause = canPause, Resume = resume, DefaultMaxAttempts = attempts };

    private static JobRequest Request(JobKind kind = JobKind.BlobVerification, JobPriority priority = JobPriority.User, string? dedup = null) =>
        new(kind, priority) { DedupKey = dedup, PayloadJson = "{}" };

    /// <summary>Counts to <paramref name="total"/>, checkpointing after each step; waits on <paramref name="gate"/> at <paramref name="blockAt"/>.</summary>
    private static Func<JobContext, Task<JobOutcome>> Counter(int total, List<int> seen, TaskCompletionSource? reached = null, int blockAt = -1, Task? gate = null) =>
        async ctx =>
        {
            var start = ctx.ReadCheckpoint<CountCheckpoint>()?.Next ?? 0;
            for (var i = start; i < total; i++)
            {
                if (i == blockAt)
                {
                    reached?.TrySetResult();
                    await gate!.WaitAsync(ctx.CancellationToken);
                }

                lock (seen)
                {
                    seen.Add(i);
                }

                await ctx.CheckpointAsync(new CountCheckpoint(i + 1), new JobProgress(i + 1, total, 0, null));
            }

            return new JobOutcome("{\"done\":true}", "done");
        };

    [Fact]
    public async Task A_job_runs_to_completion_and_its_result_is_persisted()
    {
        var seen = new List<int>();
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(5, seen)));
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        var done = await scheduler.WaitAsync(job.Id);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal([0, 1, 2, 3, 4], seen);
        Assert.Equal(5, done.ItemsDone);
        Assert.Equal(1, done.Attempt);
        Assert.Equal("{\"done\":true}", done.ResultJson);
        Assert.NotNull(done.FinishedUtc);
        Assert.Null(done.Error);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Stop_and_dispose_are_idempotent()
    {
        // The app stops the scheduler, then the host disposes the container, which tracks the same instance twice
        // (JobScheduler and its IJobScheduler forward) and so calls DisposeAsync twice. A throw here escaped the window's
        // Closed handler and ended the process with 0xC000027B (ObjectDisposedException → RO_E_CLOSED, stowed).
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions());
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        await scheduler.StopAsync(Ct);
        await scheduler.StopAsync(Ct);
        await scheduler.DisposeAsync();
        await scheduler.DisposeAsync();
        scheduler.Dispose();
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Enqueue_refuses_kinds_without_a_handler()
    {
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions());
        var scheduler = lib.Get<JobScheduler>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.EnqueueAsync(Request(JobKind.FolderScan), Ct));
    }

    [Fact]
    public async Task Duplicate_requests_return_the_active_job_instead_of_creating_another()
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(3, [], reached, 1, gate.Task));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var first = await scheduler.EnqueueAsync(Request(dedup: "verify"), Ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var second = await scheduler.EnqueueAsync(Request(dedup: "verify"), Ct);
        var third = await scheduler.EnqueueAsync(Request(dedup: "verify"), Ct);
        gate.SetResult();
        await scheduler.WaitAsync(first.Job.Id);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.False(third.Created);
        Assert.Equal(first.Job.Id, second.Job.Id);
        Assert.Equal(1, handler.Executions);
        Assert.Single(await lib.Get<IJobStore>().ListAsync(new JobListQuery(), Ct));

        // Once finished, the same key may be queued again.
        Assert.True((await scheduler.EnqueueAsync(Request(dedup: "verify"), Ct)).Created);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Disk_slots_bound_concurrency_while_cpu_jobs_run_alongside()
    {
        var release = new TaskCompletionSource();
        async Task<JobOutcome> Block(JobContext ctx)
        {
            await release.Task.WaitAsync(ctx.CancellationToken);
            return JobOutcome.Empty;
        }

        var disk = new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Block);
        var cpu = new ScriptedJobHandler(JobKind.DatabaseCheck, new JobTraits(JobResourceClass.Cpu), Block);
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(diskSlots: 1, cpuSlots: 2), disk, cpu);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add((await scheduler.EnqueueAsync(Request(JobKind.BlobVerification), Ct)).Job.Id);
            ids.Add((await scheduler.EnqueueAsync(Request(JobKind.DatabaseCheck), Ct)).Job.Id);
        }

        await JobTestKit.WaitUntilAsync(() => Task.FromResult(scheduler.ExecutingCount == 3));
        await Task.Delay(200, Ct);
        Assert.Equal(3, scheduler.ExecutingCount);
        release.SetResult();
        foreach (var id in ids)
        {
            Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(id)).State);
        }

        Assert.Equal(1, disk.MaxConcurrent);
        Assert.Equal(2, cpu.MaxConcurrent);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Jobs_sharing_a_lock_key_never_overlap()
    {
        var active = 0;
        var overlap = false;
        async Task<JobOutcome> Work(JobContext ctx)
        {
            if (Interlocked.Increment(ref active) > 1)
            {
                overlap = true;
            }

            await Task.Delay(30, ctx.CancellationToken);
            Interlocked.Decrement(ref active);
            return JobOutcome.Empty;
        }

        var a = new ScriptedJobHandler(JobKind.DatabaseCheck, new JobTraits(JobResourceClass.Cpu), Work, _ => [JobLocks.Database]);
        var b = new ScriptedJobHandler(JobKind.SearchIndexRebuild, new JobTraits(JobResourceClass.Cpu), Work, _ => [JobLocks.Database]);
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(cpuSlots: 4), a, b);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await scheduler.EnqueueAsync(Request(JobKind.DatabaseCheck), Ct)).Job.Id);
            ids.Add((await scheduler.EnqueueAsync(Request(JobKind.SearchIndexRebuild), Ct)).Job.Id);
        }

        foreach (var id in ids)
        {
            Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(id)).State);
        }

        Assert.False(overlap);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task User_jobs_run_before_older_maintenance_jobs()
    {
        var order = new List<string>();
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(canPause: false), ctx =>
        {
            lock (order)
            {
                order.Add(ctx.Job.Subject!);
            }

            return Task.FromResult(JobOutcome.Empty);
        });
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();

        // Queued before the scheduler starts, so the dispatcher sees all of them at once.
        var ids = new List<Guid>
        {
            (await scheduler.EnqueueAsync(Request(priority: JobPriority.Maintenance) with { Subject = "m1" }, Ct)).Job.Id,
            (await scheduler.EnqueueAsync(Request(priority: JobPriority.Normal) with { Subject = "n1" }, Ct)).Job.Id,
            (await scheduler.EnqueueAsync(Request(priority: JobPriority.User) with { Subject = "u1" }, Ct)).Job.Id,
            (await scheduler.EnqueueAsync(Request(priority: JobPriority.Maintenance) with { Subject = "m2" }, Ct)).Job.Id,
            (await scheduler.EnqueueAsync(Request(priority: JobPriority.User) with { Subject = "u2" }, Ct)).Job.Id,
        };
        await scheduler.StartAsync(Ct);
        foreach (var id in ids)
        {
            await scheduler.WaitAsync(id);
        }

        Assert.Equal(["u1", "u2", "n1", "m1", "m2"], order);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Pause_stops_at_a_checkpoint_and_resume_continues_from_it()
    {
        var seen = new List<int>();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(6, seen, reached, 3, gate.Task));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(await scheduler.PauseAsync(job.Id, Ct));
        var paused = await scheduler.WaitAsync(job.Id);

        Assert.Equal(JobState.Paused, paused.State);
        Assert.Equal(3, paused.ItemsDone);
        Assert.Equal([0, 1, 2], seen);
        Assert.False(paused.PauseRequested);

        handler.Run = Counter(6, seen);
        Assert.True(await scheduler.ResumeAsync(job.Id, Ct));
        var done = await scheduler.WaitAsync(job.Id);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal([0, 1, 2, 3, 4, 5], seen); // nothing repeated, nothing skipped
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Pause_is_refused_for_kinds_that_cannot_pause_and_actions_respect_state()
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var handler = new ScriptedJobHandler(JobKind.FolderScan, Disk(canPause: false), Counter(2, [], reached, 0, gate.Task));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(JobKind.FolderScan), Ct)).Job;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.False(await scheduler.PauseAsync(job.Id, Ct));
        Assert.False(await scheduler.ResumeAsync(job.Id, Ct));
        Assert.False(await scheduler.RetryAsync(job.Id, Ct));
        gate.SetResult();
        var done = await scheduler.WaitAsync(job.Id);

        Assert.Equal(JobState.Completed, done.State);
        Assert.False(await scheduler.CancelAsync(job.Id, Ct));
        Assert.False(await scheduler.PauseAsync(job.Id, Ct));
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Cancelling_a_running_job_stops_it_and_records_the_cancellation()
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(),
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(10, [], reached, 2, gate.Task)));
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var watch = Stopwatch.StartNew();
        Assert.True(await scheduler.CancelAsync(job.Id, Ct));
        var cancelled = await scheduler.WaitAsync(job.Id);
        watch.Stop();

        Assert.Equal(JobState.Cancelled, cancelled.State);
        Assert.Equal(2, cancelled.ItemsDone);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Cancellation took {watch.ElapsedMilliseconds} ms");
        var activity = await lib.Get<IActivityLog>().QueryAsync(new ActivityQuery { JobId = job.Id }, Ct);
        Assert.Contains(activity.Entries, a => a.Kind == "job.cancelled" && a.Result == ActivityResult.Cancelled);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Cancelling_a_queued_or_paused_job_never_runs_it()
    {
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(), _ => Task.FromResult(JobOutcome.Empty));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();

        var queued = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        var paused = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        Assert.True(await scheduler.PauseAsync(paused.Id, Ct));
        Assert.True(await scheduler.CancelAsync(queued.Id, Ct));
        Assert.True(await scheduler.CancelAsync(paused.Id, Ct));
        await scheduler.StartAsync(Ct);
        await Task.Delay(300, Ct);

        Assert.Equal(0, handler.Executions);
        Assert.Equal(JobState.Cancelled, (await lib.Get<IJobStore>().GetAsync(queued.Id, Ct))!.State);
        Assert.Equal(JobState.Cancelled, (await lib.Get<IJobStore>().GetAsync(paused.Id, Ct))!.State);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task A_cancel_racing_with_completion_ends_in_exactly_one_consistent_final_state()
    {
        for (var round = 0; round < 25; round++)
        {
            var effects = 0;
            var started = new TaskCompletionSource();
            var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(), async ctx =>
            {
                started.TrySetResult();
                await Task.Yield();
                Interlocked.Increment(ref effects);
                return JobOutcome.Empty; // ignores cancellation once its effect is done, like a finalizing import
            });
            using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
            var scheduler = lib.Get<JobScheduler>();
            await scheduler.StartAsync(Ct);

            var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await scheduler.CancelAsync(job.Id, Ct);
            var final = await scheduler.WaitAsync(job.Id);

            Assert.True(final.State is JobState.Completed or JobState.Cancelled, $"round {round}: {final.State}");
            Assert.Equal(1, handler.Executions);
            if (final.State == JobState.Completed)
            {
                Assert.Equal(1, effects); // a completed job is only reported after its effect happened
            }

            await scheduler.StopAsync(Ct);
        }
    }

    /// <summary>
    /// Check #2 (CHECK2-036, AUD-022): the user cancels (or pauses) and the handler fails with a transient error while stopping. The job
    /// ends Cancelled (Paused) and is never retried behind the user's back; the error is kept in its history.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_user_cancel_or_pause_wins_over_a_transient_failure_while_stopping(bool cancel)
    {
        var reached = new TaskCompletionSource();
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(attempts: 3), async ctx =>
        {
            reached.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020));
            }

            return JobOutcome.Empty;
        });
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.True(cancel ? await scheduler.CancelAsync(job.Id, Ct) : await scheduler.PauseAsync(job.Id, Ct));
        var ended = await scheduler.WaitAsync(job.Id);
        await Task.Delay(300, Ct); // a retry would be scheduled immediately with the fast options
        var final = (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!;

        Assert.Equal(cancel ? JobState.Cancelled : JobState.Paused, final.State);
        Assert.Equal(1, final.Attempt);
        Assert.Contains(await lib.Get<IJobStore>().GetErrorsAsync(job.Id, 10, Ct), e => e.Code == "io.locked");
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Transient_failures_are_retried_with_a_fresh_attempt()
    {
        var calls = 0;
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(attempts: 3), _ =>
            ++calls < 3
                ? throw new IOException("The process cannot access the file because it is being used by another process.", unchecked((int)0x80070020))
                : Task.FromResult(JobOutcome.Empty));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        await JobTestKit.WaitUntilAsync(async () => (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!.State == JobState.Completed);
        var done = (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!;
        var errors = await lib.Get<IJobStore>().GetErrorsAsync(job.Id, 10, Ct);

        Assert.Equal(3, done.Attempt);
        Assert.Null(done.Error);
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal(JobErrorSeverity.Transient, e.Severity));
        Assert.All(errors, e => Assert.Equal("io.locked", e.Code));
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Retry_exhaustion_fails_the_job_with_structured_errors_and_activity()
    {
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(attempts: 3), _ => throw new TimeoutException("device timed out"));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        await scheduler.WaitAsync(job.Id); // settled = outcome and activity recorded
        var failed = (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!;
        var errors = await lib.Get<IJobStore>().GetErrorsAsync(job.Id, 10, Ct);

        Assert.Equal(3, handler.Executions);
        Assert.Equal(3, failed.Attempt);
        Assert.Equal("device timed out", failed.Error);
        Assert.Equal(3, errors.Count);
        Assert.Equal(JobErrorSeverity.Permanent, errors[0].Severity); // newest first: the last attempt gave up
        Assert.Equal(2, errors.Count(e => e.Severity == JobErrorSeverity.Transient));
        var activity = await lib.Get<IActivityLog>().QueryAsync(new ActivityQuery { JobId = job.Id }, Ct);
        Assert.Contains(activity.Entries, a => a.Kind == "job.failed" && a.Result == ActivityResult.Failed);
        Assert.Equal(1, (await lib.Get<IJobStore>().CountAsync(Ct)).Failed);

        // The user can retry: the attempt counter starts again.
        handler.Run = _ => Task.FromResult(JobOutcome.Empty);
        Assert.True(await scheduler.RetryAsync(job.Id, Ct));
        var retried = await scheduler.WaitAsync(job.Id);
        Assert.Equal(JobState.Completed, retried.State);
        Assert.Equal(1, retried.Attempt);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Permanent_failures_are_not_retried()
    {
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, Disk(attempts: 5),
            _ => throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)));
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(), handler);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        var failed = await scheduler.WaitAsync(job.Id);

        Assert.Equal(JobState.Failed, failed.State);
        Assert.Equal(1, handler.Executions);
        var error = Assert.Single(await lib.Get<IJobStore>().GetErrorsAsync(job.Id, 10, Ct));
        Assert.Equal("io.disk-full", error.Code);
        Assert.Equal(JobErrorSeverity.Permanent, error.Severity);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Graceful_shutdown_interrupts_and_the_next_start_resumes_from_the_checkpoint()
    {
        using var dir = new TestDirectory();
        var seen = new List<int>();
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        Guid id;
        var first = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null,
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(8, seen, reached, 4, gate.Task)));
        try
        {
            var scheduler = first.Get<JobScheduler>();
            await scheduler.StartAsync(Ct);
            id = (await scheduler.EnqueueAsync(Request(), Ct)).Job.Id;
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await scheduler.StopAsync(Ct);
            var stopped = (await first.Get<IJobStore>().GetAsync(id, Ct))!;
            Assert.Equal(JobState.Interrupted, stopped.State);
            Assert.Contains("closed", stopped.StateReason, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(4, stopped.ItemsDone);
        }
        finally
        {
            first.CloseKeepingFiles();
        }

        using var second = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null,
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(8, seen)));
        var restarted = second.Get<JobScheduler>();
        await restarted.StartAsync(Ct);
        var done = await restarted.WaitAsync(id);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7], seen);
        await restarted.StopAsync(Ct);
    }

    [Fact]
    public async Task Unexpected_termination_is_reconciled_as_interrupted_and_automatic_kinds_resume()
    {
        using var dir = new TestDirectory();
        var seen = new List<int>();
        var never = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        Guid id;
        var crashed = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null,
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(6, seen, reached, 3, never.Task)));
        var scheduler = crashed.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        id = (await scheduler.EnqueueAsync(Request(), Ct)).Job.Id;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(JobState.Running, (await crashed.Get<IJobStore>().GetAsync(id, Ct))!.State);

        // Simulated termination: the process "dies" — no StopAsync, the row is left Running in the database.
        crashed.CloseKeepingFiles();

        using var second = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null,
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(6, seen)));
        var watch = Stopwatch.StartNew();
        await second.Get<JobScheduler>().StartAsync(Ct);
        var recoveryMs = watch.ElapsedMilliseconds;
        var done = await second.Get<JobScheduler>().WaitAsync(id);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(2, done.Attempt);
        Assert.Equal([0, 1, 2, 3, 4, 5], seen);
        var activity = await second.Get<IActivityLog>().QueryAsync(new ActivityQuery { JobId = id }, Ct);
        Assert.Contains(activity.Entries, a => a.Kind == "job.interrupted" && a.Category == ActivityCategory.Recovery);
        Assert.True(recoveryMs < 5000, $"Restart reconciliation took {recoveryMs} ms");
        await second.Get<JobScheduler>().StopAsync(Ct);
    }

    [Fact]
    public async Task Interrupted_jobs_that_need_a_decision_wait_for_the_user()
    {
        using var dir = new TestDirectory();
        var never = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        var traits = Disk(resume: ResumePolicy.UserDecision);
        var crashed = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null,
            new ScriptedJobHandler(JobKind.ManagedImport, traits, Counter(3, [], reached, 1, never.Task)));
        await crashed.Get<JobScheduler>().StartAsync(Ct);
        var id = (await crashed.Get<JobScheduler>().EnqueueAsync(Request(JobKind.ManagedImport), Ct)).Job.Id;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        crashed.CloseKeepingFiles();

        var handler = new ScriptedJobHandler(JobKind.ManagedImport, traits, Counter(3, []));
        using var second = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null, handler);
        var scheduler = second.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        await Task.Delay(300, Ct);

        Assert.Equal(JobState.Interrupted, (await second.Get<IJobStore>().GetAsync(id, Ct))!.State);
        Assert.Equal(0, handler.Executions);
        Assert.True(await scheduler.ResumeAsync(id, Ct));
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(id)).State);
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task A_pause_requested_before_a_crash_is_honoured_after_restart()
    {
        using var dir = new TestDirectory();
        var crashed = await TestLibrary.CreateAsync(dir);
        var store = crashed.Get<IJobStore>();
        var job = (await store.EnqueueAsync(new NewJobRecord(Request(), JobResourceClass.Disk, 3), Ct)).Job;
        Assert.NotNull(await store.TryClaimAsync(job.Id, crashed.Clock.UtcNow, Ct));
        await store.SetRequestFlagsAsync(job.Id, pauseRequested: true, cancelRequested: null, Ct);
        crashed.CloseKeepingFiles();

        using var second = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(), null,
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), _ => Task.FromResult(JobOutcome.Empty)));
        await second.Get<JobScheduler>().StartAsync(Ct);

        Assert.Equal(JobState.Paused, (await second.Get<IJobStore>().GetAsync(job.Id, Ct))!.State);
        await second.Get<JobScheduler>().StopAsync(Ct);
    }

    [Fact]
    public async Task A_running_maintenance_job_yields_its_slot_to_a_user_job_and_continues_later()
    {
        var seen = new List<int>();
        var userRan = new TaskCompletionSource();
        var maintenance = new ScriptedJobHandler(JobKind.BlobVerification, Disk(), async ctx =>
        {
            var start = ctx.ReadCheckpoint<CountCheckpoint>()?.Next ?? 0;
            for (var i = start; i < 50; i++)
            {
                lock (seen)
                {
                    seen.Add(i);
                }

                await Task.Delay(10, ctx.CancellationToken);
                await ctx.CheckpointAsync(new CountCheckpoint(i + 1), new JobProgress(i + 1, 50, 0, null));
            }

            return JobOutcome.Empty;
        });
        var user = new ScriptedJobHandler(JobKind.DuplicateAnalysis, Disk(), _ =>
        {
            userRan.TrySetResult();
            return Task.FromResult(JobOutcome.Empty);
        });
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(diskSlots: 1), maintenance, user);
        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        var m = (await scheduler.EnqueueAsync(Request(priority: JobPriority.Maintenance), Ct)).Job;
        await JobTestKit.WaitUntilAsync(() => Task.FromResult(seen.Count > 3));
        var u = (await scheduler.EnqueueAsync(Request(JobKind.DuplicateAnalysis), Ct)).Job;
        await userRan.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(u.Id)).State);
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(m.Id)).State);

        Assert.Equal(Enumerable.Range(0, 50), seen.Distinct().Order());
        Assert.True(seen.Count - 50 <= 1, "at most the step in flight is repeated after yielding");
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task Progress_is_published_live_and_persisted_with_checkpoints()
    {
        var gate = new TaskCompletionSource();
        var reached = new TaskCompletionSource();
        using var lib = await JobTestKit.CreateAsync(JobTestKit.FastOptions(),
            new ScriptedJobHandler(JobKind.BlobVerification, Disk(), Counter(4, [], reached, 2, gate.Task)));
        var scheduler = lib.Get<JobScheduler>();
        var events = new List<JobChangedEventArgs>();
        scheduler.JobChanged += (_, e) =>
        {
            lock (events)
            {
                events.Add(e);
            }
        };
        await scheduler.StartAsync(Ct);

        var job = (await scheduler.EnqueueAsync(Request(), Ct)).Job;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(2, scheduler.GetLiveProgress(job.Id)?.ItemsDone);
        var persisted = (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!;
        Assert.Equal(JobState.Running, persisted.State);
        Assert.Equal(2, persisted.ItemsDone);
        Assert.Equal(0.5, persisted.Fraction);
        gate.SetResult();
        await scheduler.WaitAsync(job.Id);

        lock (events)
        {
            Assert.Contains(events, e => e.Job.State == JobState.Pending);
            Assert.Contains(events, e => e.Job.State == JobState.Running && e.LiveProgress is not null);
            Assert.Contains(events, e => e.Job.State == JobState.Completed);
        }

        await scheduler.StopAsync(Ct);
    }
}
