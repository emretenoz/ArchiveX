using ArchiveX.App.Views;

namespace ArchiveX.App.Navigation;

/// <summary>A sidebar destination. <see cref="PlannedPhase"/> is set while the section is not implemented.</summary>
public sealed record NavigationSection(string Key, Type PageType, int? PlannedPhase = null);

/// <summary>
/// Maps sidebar keys to pages. The key is always passed as the navigation parameter, so one page type
/// can serve several sections (All Files / Managed Archive) and back navigation restores the selection.
/// </summary>
public static class NavigationCatalog
{
    public const string Dashboard = "Dashboard";
    public const string AllFiles = "AllFiles";
    public const string Managed = "Managed";
    public const string Referenced = "Referenced";
    public const string Settings = "Settings";

    private static readonly Dictionary<string, NavigationSection> Sections = new(StringComparer.Ordinal)
    {
        [Dashboard] = new(Dashboard, typeof(DashboardPage)),
        [AllFiles] = new(AllFiles, typeof(LibraryPage)),
        [Managed] = new(Managed, typeof(LibraryPage)),
        [Referenced] = new(Referenced, typeof(SourcesPage)),
        ["Collections"] = new("Collections", typeof(PlaceholderPage), 4),
        ["Tags"] = new("Tags", typeof(PlaceholderPage), 4),
        ["Recent"] = new("Recent", typeof(PlaceholderPage), 4),
        ["Duplicates"] = new("Duplicates", typeof(PlaceholderPage), 4),
        ["Integrity"] = new("Integrity", typeof(PlaceholderPage), 6),
        ["Activity"] = new("Activity", typeof(PlaceholderPage), 6),
        [Settings] = new(Settings, typeof(SettingsPage)),
    };

    public static bool TryGet(string key, out NavigationSection section) =>
        Sections.TryGetValue(key, out section!);

    public static NavigationSection? FindByPage(Type pageType, object? parameter) =>
        parameter is string key && Sections.TryGetValue(key, out var section) && section.PageType == pageType
            ? section
            : Sections.Values.FirstOrDefault(s => s.PageType == pageType);
}
