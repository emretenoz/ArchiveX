using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Storage;

namespace ArchiveX.App.Services;

// Phase 11 (ADR-081): the few things a view model needs from the UI framework, as small interfaces. ArchiveX.App implements
// them with WinUI; tests implement them with plain .NET. Nothing here may reference Microsoft.UI.* (ArchitectureTests).

/// <summary>Localized strings for code. XAML uses x:Uid against the same Resources.resw files.</summary>
public interface ILocalizer
{
    /// <summary>A resource string; property resources use <c>Key/Property</c> (for example <c>Nav_AllFiles/Content</c>).</summary>
    string GetString(string key);

    string Format(string key, params object[] args);
}

/// <summary>Severity of an in-page message. Values match WinUI <c>NoticeSeverity</c> one to one.</summary>
public enum NoticeSeverity
{
    Informational = 0,
    Success = 1,
    Warning = 2,
    Error = 3,
}

/// <summary>The UI thread's queue: view models use it to marshal background events (job progress) back to the UI thread.</summary>
public interface IUiDispatcher
{
    /// <summary>Queues <paramref name="action"/> on the UI thread; false when the queue is shut down (the window closed).</summary>
    bool TryEnqueue(Action action);

    /// <summary>A one-shot timer that ticks on the UI thread (used to coalesce bursts of events).</summary>
    IUiTimer CreateTimer(TimeSpan interval);
}

/// <summary>A non-repeating UI-thread timer. <see cref="Restart"/> while running starts the interval again.</summary>
public interface IUiTimer
{
    event EventHandler? Tick;

    void Restart();

    void Cancel();
}

/// <summary>Turns preview engine output into displayable images. The result is opaque here (a XAML ImageSource in the app).</summary>
public interface IImageFactory
{
    /// <summary>Decodes an encoded thumbnail at the size it is shown.</summary>
    Task<object> FromEncodedAsync(ReadOnlyMemory<byte> encoded, int decodePixelWidth);

    /// <summary>Wraps already decoded BGRA pixels (no second decode).</summary>
    object FromRaster(RasterImage image);

    /// <summary>An animated image the UI decoder plays.</summary>
    Task<object> AnimatedAsync(ReadOnlyMemory<byte> bytes);
}

/// <summary>Version and build facts of this process (About section and Dashboard), computed once by the app.</summary>
public sealed record AppFacts(
    string Version,
    string FileVersion,
    string Configuration,
    string? Commit,
    string Runtime,
    string OperatingSystem,
    PackageFacts? Package)
{
    /// <summary>Facts for tests and design-time use.</summary>
    public static AppFacts Unknown { get; } = new("0.0.0", "0.0.0.0", "unknown", null, "unknown", "unknown", null);
}

/// <summary>MSIX identity when running from an installed package.</summary>
public sealed record PackageFacts(string FullName, string FamilyName, string Version, string InstalledPath, string SignatureKind);

/// <summary>Results of work done at startup that the UI should surface.</summary>
public sealed class StartupState
{
    /// <summary>Language in effect for this process; a changed preference applies after restart.</summary>
    public ArchiveX.Application.Settings.LanguagePreference Language { get; set; }

    public RecoveryReport? Recovery { get; set; }

    /// <summary>Outcome of a database restore applied at this start (scheduled and confirmed in the previous session).</summary>
    public RestoreOutcome? Restore { get; set; }
}

/// <summary>Moves the main window to a sidebar destination (<c>NavigationKeys</c>) or a scoped library view.</summary>
public interface INavigationService
{
    /// <returns>False when the destination is unknown or navigation was declined.</returns>
    bool Navigate(string destination);
}
