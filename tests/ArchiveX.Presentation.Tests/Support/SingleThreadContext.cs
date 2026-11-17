using System.Collections.Concurrent;

namespace ArchiveX.Presentation.Tests.Support;

/// <summary>
/// A dedicated thread with a <see cref="SynchronizationContext"/> that runs every continuation on that thread — the same
/// affinity a WinUI dispatcher gives view-model code. Tests use it to tell work that stayed on the "UI thread" from work that
/// was moved off it.
/// </summary>
public sealed class SingleThreadContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

    [ThreadStatic]
    private static bool _isUiThread;

    [ThreadStatic]
    private static Guid _token;

    /// <summary>Unique per test UI thread (managed thread ids are reused, tokens are not).</summary>
    public static Guid CurrentToken => _token;

    /// <summary>True on a thread created by <see cref="RunAsync"/> (the predicate given to UiThreadGuard).</summary>
    public static bool IsUiThread => _isUiThread;

    /// <summary>Work posted after the test work finished (a fire-and-forget continuation) runs on the thread pool instead.</summary>
    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }
    }

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    /// <summary>Runs <paramref name="work"/> on a fresh UI-like thread until it completes; returns that thread's id.</summary>
    public static Task<UiThreadRun> RunAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource<UiThreadRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            _isUiThread = true;
            _token = Guid.NewGuid();
            var context = new SingleThreadContext();
            SetSynchronizationContext(context);
            var id = Environment.CurrentManagedThreadId;
            Task task;
            try
            {
                task = work();
            }
            catch (Exception ex)
            {
                done.SetException(ex);
                return;
            }

            task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in context._queue.GetConsumingEnumerable())
            {
                callback(state);
            }

            if (task.Exception is { } failure)
            {
                done.SetException(failure.InnerExceptions);
            }
            else
            {
                done.SetResult(new UiThreadRun(id, _token));
            }
        })
        { IsBackground = true, Name = "Test UI thread" };
        thread.Start();
        return done.Task;
    }
}

/// <summary>The test UI thread a piece of work ran on.</summary>
public sealed record UiThreadRun(int ThreadId, Guid Token);
