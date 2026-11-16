using ArchiveX.App.Views;

namespace ArchiveX.App.Navigation;

/// <summary>A sidebar destination. <see cref="PlannedPhase"/> is set while the section is not implemented.</summary>
public sealed record NavigationSection(string Key, Type PageType, int? PlannedPhase = null);

public static class NavigationCatalog
{
    public const string Dashboard = "Dashboard";
    public const string Settings = "Settings";

    private static readonly Dictionary<string, NavigationSection> Sections = new(StringComparer.Ordinal)
    {
        [Dashboard] = new(Dashboard, typeof(DashboardPage)),
        ["AllFiles"] = new("AllFiles", typeof(PlaceholderPage), 3),
        ["Managed"] = new("Managed", typeof(PlaceholderPage), 3),
        ["Referenced"] = new("Referenced", typeof(PlaceholderPage), 3),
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
        Sections.Values.FirstOrDefault(s =>
            s.PageType == pageType && (s.PageType != typeof(PlaceholderPage) || Equals(s.Key, parameter)));
}
