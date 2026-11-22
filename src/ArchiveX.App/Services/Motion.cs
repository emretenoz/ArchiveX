using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace ArchiveX.App.Services;

/// <summary>
/// Phase 18: the Windows "Animation effects" setting (Settings &gt; Accessibility &gt; Visual effects). When it is off, ArchiveX
/// navigates without page transitions and drops its own decorative motion; status stays visible as text either way.
/// </summary>
public static class Motion
{
    private static readonly UISettings Settings = new();

    /// <summary>Read on every use: the user may change the setting while ArchiveX runs.</summary>
    public static bool AnimationsEnabled
    {
        get
        {
            try
            {
                return Settings.AnimationsEnabled;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return true;
            }
        }
    }

    public static NavigationTransitionInfo PageTransition() =>
        AnimationsEnabled ? new EntranceNavigationTransitionInfo() : new SuppressNavigationTransitionInfo();

    public static NavigationTransitionInfo DrillIn() =>
        AnimationsEnabled ? new DrillInNavigationTransitionInfo() : new SuppressNavigationTransitionInfo();
}
