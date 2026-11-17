using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using ArchiveX.Application.Abstractions;

namespace ArchiveX.Presentation.Tests.Support;

/// <summary>Turns on the "no database call on the UI thread" instrumentation for the test UI threads.</summary>
internal static class ModuleSetup
{
    /// <summary>Violations by test UI thread token (each test looks only at its own UI thread).</summary>
    public static ConcurrentBag<(Guid Token, UiThreadViolationEventArgs Violation)> Violations { get; } = [];

    [ModuleInitializer]
    public static void Initialize()
    {
        UiThreadGuard.IsUiThread = static () => SingleThreadContext.IsUiThread;
        UiThreadGuard.Violation += static (_, v) => Violations.Add((SingleThreadContext.CurrentToken, v));
    }
}
