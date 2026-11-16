using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Tests.Support;

/// <summary>A job handler whose behaviour is supplied by the test.</summary>
public sealed class ScriptedJobHandler : IJobHandler
{
    private int _executions;
    private int _concurrent;
    private int _maxConcurrent;

    public ScriptedJobHandler(JobKind kind, JobTraits traits, Func<JobContext, Task<JobOutcome>> run, Func<JobRecord, IReadOnlyCollection<string>>? locks = null)
    {
        Kind = kind;
        Traits = traits;
        Run = run;
        Locks = locks ?? (_ => []);
    }

    public JobKind Kind { get; }

    public JobTraits Traits { get; }

    public Func<JobContext, Task<JobOutcome>> Run { get; set; }

    public Func<JobRecord, IReadOnlyCollection<string>> Locks { get; set; }

    public int Executions => Volatile.Read(ref _executions);

    public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => Locks(job);

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        Interlocked.Increment(ref _executions);
        var now = Interlocked.Increment(ref _concurrent);
        int seen;
        while ((seen = Volatile.Read(ref _maxConcurrent)) < now && Interlocked.CompareExchange(ref _maxConcurrent, now, seen) != seen)
        {
        }

        try
        {
            return await Run(context);
        }
        finally
        {
            Interlocked.Decrement(ref _concurrent);
        }
    }
}

/// <summary>Builds a real library (SQLite, migrations) with a job scheduler and the given handlers.</summary>
public static class JobTestKit
{
    public static JobSchedulerOptions FastOptions(int diskSlots = 1, int cpuSlots = 2) => new()
    {
        DiskSlots = diskSlots,
        CpuSlots = cpuSlots,
        RetryBaseDelay = TimeSpan.Zero,
        CheckpointInterval = TimeSpan.Zero,
        IdlePollInterval = TimeSpan.FromMilliseconds(50),
        ProgressEventInterval = TimeSpan.Zero,
    };

    public static Task<TestLibrary> CreateAsync(TestDirectory directory, JobSchedulerOptions options, Action<IServiceCollection>? configure, params IJobHandler[] handlers) =>
        TestLibrary.CreateAsync(directory, s =>
        {
            configure?.Invoke(s);
            foreach (var handler in handlers)
            {
                s.AddSingleton<IJobHandler>(handler);
            }

            s.Replace(ServiceDescriptor.Singleton(options));
        });

    public static Task<TestLibrary> CreateAsync(JobSchedulerOptions options, params IJobHandler[] handlers) =>
        CreateAsync(new TestDirectory(), options, null, handlers);

    public static async Task<JobRecord> WaitAsync(this JobScheduler scheduler, Guid id, TimeSpan? timeout = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        return await scheduler.WaitForSettledAsync(id, cts.Token);
    }

    /// <summary>Polls until <paramref name="condition"/> holds (for states that are not "settled", such as Running).</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not reached in time.");
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
