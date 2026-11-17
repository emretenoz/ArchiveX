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

    /// <summary>True on a thread created by <see cref="RunAsync"/> (the predicate given to UiThreadGuard).</summary>
    public static bool IsUiThread => _isUiThread;

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

    /// <summary>Runs <paramref name="work"/> on a fresh UI-like thread until it completes; returns that thread's id.</summary>
    public static Task<int> RunAsync(Func<Task> work)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            _isUiThread = true;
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
                done.SetResult(id);
            }
        })
        { IsBackground = true, Name = "Test UI thread" };
        thread.Start();
        return done.Task;
    }
}
