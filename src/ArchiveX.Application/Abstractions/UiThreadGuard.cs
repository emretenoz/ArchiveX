namespace ArchiveX.Application.Abstractions;

/// <summary>
/// Phase 11 instrumentation for the rule "no database call on the UI thread" (docs/MILESTONES.md, Phase 11). The UI host tells
/// the guard how to recognise its UI thread; the database layer reports every connection opened there. The app logs each
/// violation with its stack; the presentation tests assert that none happens while view models run on a UI-like thread.
/// Without a host predicate (services, tests that do not opt in) the guard does nothing.
/// </summary>
public static class UiThreadGuard
{
    private static Func<bool>? _isUiThread;

    /// <summary>Raised on the offending thread with the operation name. Handlers must not throw.</summary>
    public static event EventHandler<UiThreadViolationEventArgs>? Violation;

    /// <summary>Set once by the UI host (and by tests for their own UI-like threads).</summary>
    public static Func<bool>? IsUiThread
    {
        get => Volatile.Read(ref _isUiThread);
        set => Volatile.Write(ref _isUiThread, value);
    }

    /// <summary>Total violations since start (diagnostics).</summary>
    public static int Count => Volatile.Read(ref _count);

    private static int _count;

    /// <summary>Records a violation when called on the UI thread. Never throws: the operation itself still runs.</summary>
    public static void Check(string operation)
    {
        var predicate = IsUiThread;
        if (predicate is null || !predicate())
        {
            return;
        }

        Interlocked.Increment(ref _count);
        Violation?.Invoke(null, new UiThreadViolationEventArgs(operation, Environment.CurrentManagedThreadId, Environment.StackTrace));
    }
}

/// <summary>A blocking operation that ran on the UI thread.</summary>
public sealed class UiThreadViolationEventArgs(string operation, int threadId, string stackTrace) : EventArgs
{
    public string Operation { get; } = operation;

    public int ThreadId { get; } = threadId;

    public string StackTrace { get; } = stackTrace;
}
