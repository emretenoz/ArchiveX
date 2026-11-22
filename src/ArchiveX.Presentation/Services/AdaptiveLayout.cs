namespace ArchiveX.App.Services;

/// <summary>Phase 18: layout values that follow the Windows text size (Settings &gt; Accessibility &gt; Text size).</summary>
public static class AdaptiveLayout
{
    /// <summary>Sidebar width at 100 % text size (the Phase 11 value).</summary>
    public const double SidebarWidthAtDefaultText = 260;

    /// <summary>Icon column and padding of a sidebar item: they do not grow with the text size.</summary>
    private const double SidebarFixedPart = 56;

    /// <summary>
    /// Width of the open sidebar for a text scale factor (1.0–2.25). Only the label part grows, so the longest English and Turkish
    /// labels ("Referenced Folders", "Arka Plan Görevleri") stay readable at 200 % instead of being cut off (found in the Phase 18
    /// text-scaling check).
    /// </summary>
    public static double SidebarWidth(double textScaleFactor)
    {
        var scale = Clamp(textScaleFactor);
        return Math.Round(SidebarFixedPart + ((SidebarWidthAtDefaultText - SidebarFixedPart) * scale));
    }

    /// <summary>Page width from which the library shows its details pane at 100 % text (the Phase 11 rule: a 1,100 px window
    /// with the 260 px sidebar).</summary>
    public const double LibraryDetailsMinWidth = 840;

    /// <summary>Page width under which the library toolbar shows Import as an icon at 100 % text.</summary>
    public const double LibraryFullToolbarMinWidth = 900;

    /// <summary>
    /// Library layout for the width of the page and the text scale. Widths grow with the text by 75 % of the scale step: most of a
    /// row or toolbar is text, the rest (icons, padding) stays. At 100 % text the details pane appears exactly where it did before.
    /// </summary>
    public static (bool ShowDetails, bool CompactToolbar) LibraryLayout(double pageWidth, double textScaleFactor)
    {
        var growth = 1 + (0.75 * (Clamp(textScaleFactor) - 1));
        var showDetails = pageWidth >= LibraryDetailsMinWidth * growth;
        var compactToolbar = pageWidth < LibraryFullToolbarMinWidth * growth;
        return (showDetails, compactToolbar);
    }

    private static double Clamp(double textScaleFactor) =>
        double.IsFinite(textScaleFactor) ? Math.Clamp(textScaleFactor, 1.0, 2.25) : 1.0;
}
