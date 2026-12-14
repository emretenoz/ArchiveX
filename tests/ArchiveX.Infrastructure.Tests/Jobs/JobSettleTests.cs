using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Jobs;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Infrastructure.Tests.Jobs;

/// <summary>
/// Found in the round-5 Release pipeline (DialogAndPumpTests failed once under load): a job leaves the running set, then the scheduler
/// reads its record and only then raises the final JobChanged event. A WaitForSettledAsync that started in that gap returned at once,
/// and observers saw the job's last event after the waiter had returned. "Settled" now includes that final event.
/// </summary>
public class JobSettleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Holds the first read of a job after it completed (the scheduler's own read before its final event) until released.</summary>
    private sealed class HoldingJobStore(IJobStore inner) : IJobStore
    {
        private int _armed;

        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JobRecord?> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _armed, 2, 1) == 1)
            {
                Held.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return await inner.GetAsync(id, cancellationToken);
        }

        public async Task<bool> TransitionAsync(Guid id, JobTransition transition, CancellationToken cancellationToken = default)
        {
            var done = await inner.TransitionAsync(id, transition, cancellationToken);
            if (done && transition.To == JobState.Completed)
            {
                Interlocked.CompareExchange(ref _armed, 1, 0);
            }

            return done;
        }

        public Task<JobEnqueueResult> EnqueueAsync(NewJobRecord job, CancellationToken cancellationToken = default) => inner.EnqueueAsync(job, cancellationToken);

        public Task<IReadOnlyList<JobRecord>> ListAsync(JobListQuery query, CancellationToken cancellationToken = default) => inner.ListAsync(query, cancellationToken);

        public Task<JobCounts> CountAsync(CancellationToken cancellationToken = default) => inner.CountAsync(cancellationToken);

        public Task<IReadOnlyList<JobRecord>> GetRunnableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default) =>
            inner.GetRunnableAsync(now, limit, cancellationToken);

        public Task<DateTimeOffset?> GetNextRetryAsync(DateTimeOffset now, CancellationToken cancellationToken = default) => inner.GetNextRetryAsync(now, cancellationToken);

        public Task<JobRecord?> TryClaimAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken = default) => inner.TryClaimAsync(id, now, cancellationToken);

        public Task<bool> SaveProgressAsync(Guid id, JobProgress progress, string? checkpointJson, CancellationToken cancellationToken = default) =>
            inner.SaveProgressAsync(id, progress, checkpointJson, cancellationToken);

        public Task SetRequestFlagsAsync(Guid id, bool? pauseRequested, bool? cancelRequested, CancellationToken cancellationToken = default) =>
            inner.SetRequestFlagsAsync(id, pauseRequested, cancelRequested, cancellationToken);

        public Task RecordErrorAsync(Guid id, int attempt, JobErrorSeverity severity, string code, string message, string? target, CancellationToken cancellationToken = default) =>
            inner.RecordErrorAsync(id, attempt, severity, code, message, target, cancellationToken);

        public Task<IReadOnlyList<JobErrorRecord>> GetErrorsAsync(Guid id, int limit, CancellationToken cancellationToken = default) => inner.GetErrorsAsync(id, limit, cancellationToken);

        public Task<bool> AcknowledgeAsync(Guid id, CancellationToken cancellationToken = default) => inner.AcknowledgeAsync(id, cancellationToken);

        public Task<IReadOnlyList<JobRecord>> ReconcileAfterRestartAsync(string reason, CancellationToken cancellationToken = default) =>
            inner.ReconcileAfterRestartAsync(reason, cancellationToken);

        public Task<int> PruneCompletedAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default) => inner.PruneCompletedAsync(olderThan, cancellationToken);
    }

    [Fact]
    public async Task A_wait_that_starts_before_the_final_event_returns_only_after_it()
    {
        HoldingJobStore? store = null;
        using var dir = new TestDirectory();
        var handler = new ScriptedJobHandler(JobKind.BlobVerification, new JobTraits(JobResourceClass.Disk), _ => Task.FromResult(JobOutcome.Empty));
        using var library = await JobTestKit.CreateAsync(dir, JobTestKit.FastOptions(),
            s => s.Replace(ServiceDescriptor.Singleton<IJobStore>(sp => store = new HoldingJobStore(ActivatorUtilities.CreateInstance<SqliteJobStore>(sp)))),
            handler);
        var scheduler = (JobScheduler)library.Get<IJobScheduler>();
        var finalEvents = 0;
        scheduler.JobChanged += (_, e) =>
        {
            if (e.Job.State == JobState.Completed && e.LiveProgress is null)
            {
                Interlocked.Increment(ref finalEvents);
            }
        };
        await scheduler.StartAsync(Ct);
        var job = (await scheduler.EnqueueAsync(new JobRequest(JobKind.BlobVerification, JobPriority.User) { Subject = "s" }, Ct)).Job;
        await store!.Held.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct); // completed and released, final event not raised yet
        var completedEventsBefore = Volatile.Read(ref finalEvents);

        var wait = scheduler.WaitForSettledAsync(job.Id, Ct);
        await Task.Delay(300, Ct);
        Assert.False(wait.IsCompleted, "The wait returned before the job's final event was raised.");

        store.Release.TrySetResult();
        var settled = await wait.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(JobState.Completed, settled.State);
        Assert.True(Volatile.Read(ref finalEvents) > completedEventsBefore);
        await scheduler.StopAsync(Ct);
    }
}
