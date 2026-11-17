namespace ArchiveX.App.Services;

/// <summary>Forwards navigation requests to the main window (set when the window is created).</summary>
public sealed class ShellNavigator : INavigationService
{
    public Func<string, bool>? Target { get; set; }

    public bool Navigate(string destination) => Target?.Invoke(destination) ?? false;
}
