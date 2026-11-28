using ArchiveX.App.Views;

namespace ArchiveX.App.Navigation;

/// <summary>A sidebar destination and the page that shows it.</summary>
public sealed record NavigationSection(string Key, Type PageType);

/// <summary>
/// Maps sidebar keys (<see cref="NavigationKeys"/>) to pages. A library view of one collection or tag uses a scoped parameter
/// (<c>Collection:{id}</c>, <c>Tag:{id}</c>, see <see cref="LibraryScope"/>) that highlights the owning section.
/// </summary>
public static class NavigationCatalog
{
    public const string Dashboard = NavigationKeys.Dashboard;
    public const string Settings = NavigationKeys.Settings;

    private static readonly Dictionary<string, NavigationSection> Sections = new(StringComparer.Ordinal)
    {
        [NavigationKeys.Dashboard] = new(NavigationKeys.Dashboard, typeof(DashboardPage)),
        [NavigationKeys.AllFiles] = new(NavigationKeys.AllFiles, typeof(LibraryPage)),
        [NavigationKeys.Managed] = new(NavigationKeys.Managed, typeof(LibraryPage)),
        [NavigationKeys.Favorites] = new(NavigationKeys.Favorites, typeof(LibraryPage)),
        [NavigationKeys.Referenced] = new(NavigationKeys.Referenced, typeof(SourcesPage)),
        [NavigationKeys.Collections] = new(NavigationKeys.Collections, typeof(CollectionsPage)),
        [NavigationKeys.Tags] = new(NavigationKeys.Tags, typeof(TagsPage)),
        [NavigationKeys.Recent] = new(NavigationKeys.Recent, typeof(LibraryPage)),
        [NavigationKeys.Duplicates] = new(NavigationKeys.Duplicates, typeof(DuplicatesPage)),
        [NavigationKeys.Trash] = new(NavigationKeys.Trash, typeof(TrashPage)),
        [NavigationKeys.Automation] = new(NavigationKeys.Automation, typeof(AutomationPage)),
        [NavigationKeys.DeviceSync] = new(NavigationKeys.DeviceSync, typeof(DeviceSyncPage)),
        [NavigationKeys.Plugins] = new(NavigationKeys.Plugins, typeof(PluginsPage)),
        [NavigationKeys.Integrity] = new(NavigationKeys.Integrity, typeof(IntegrityPage)),
        [NavigationKeys.Tasks] = new(NavigationKeys.Tasks, typeof(BackgroundTasksPage)),
        [NavigationKeys.Operations] = new(NavigationKeys.Operations, typeof(OperationsPage)),
        [NavigationKeys.Recovery] = new(NavigationKeys.Recovery, typeof(RecoveryPage)),
        [NavigationKeys.Activity] = new(NavigationKeys.Activity, typeof(ActivityPage)),
        [NavigationKeys.Diagnostics] = new(NavigationKeys.Diagnostics, typeof(DiagnosticsPage)),
        [NavigationKeys.Settings] = new(NavigationKeys.Settings, typeof(SettingsPage)),
    };

    public static bool TryGet(string key, out NavigationSection section) =>
        Sections.TryGetValue(key, out section!);

    /// <summary>The page for a navigation parameter, including scoped library views.</summary>
    public static bool TryResolve(string parameter, out NavigationSection section)
    {
        if (Sections.TryGetValue(parameter, out section!))
        {
            return true;
        }

        if (LibraryScope.FromParameter(parameter) is { Kind: not LibraryScopeKind.Section })
        {
            section = new NavigationSection(parameter, typeof(LibraryPage));
            return true;
        }

        return false;
    }

    public static NavigationSection? FindByPage(Type pageType, object? parameter)
    {
        if (parameter is string key)
        {
            if (Sections.TryGetValue(key, out var section) && section.PageType == pageType)
            {
                return section;
            }

            if (LibraryScope.FromParameter(key).OwnerSection is { } owner)
            {
                return Sections[owner];
            }
        }

        return Sections.Values.FirstOrDefault(s => s.PageType == pageType);
    }
}
