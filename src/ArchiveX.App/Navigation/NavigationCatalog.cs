using ArchiveX.App.Views;

namespace ArchiveX.App.Navigation;

/// <summary>A sidebar destination. <see cref="PlannedPhase"/> is set while the section is not implemented.</summary>
public sealed record NavigationSection(string Key, Type PageType, int? PlannedPhase = null);

/// <summary>
/// Maps sidebar keys to pages. The key is always passed as the navigation parameter, so one page type
/// can serve several sections (All Files / Managed Archive / Favorites / Recent) and back navigation
/// restores the selection. A library view of one collection or tag uses a scoped parameter
/// (<c>Collection:{id}</c>, <c>Tag:{id}</c>) that highlights the owning section.
/// </summary>
public static class NavigationCatalog
{
    public const string Dashboard = "Dashboard";
    public const string AllFiles = "AllFiles";
    public const string Managed = "Managed";
    public const string Favorites = "Favorites";
    public const string Referenced = "Referenced";
    public const string Collections = "Collections";
    public const string Tags = "Tags";
    public const string Recent = "Recent";
    public const string Duplicates = "Duplicates";
    public const string Integrity = "Integrity";
    public const string Tasks = "Tasks";
    public const string Recovery = "Recovery";
    public const string Activity = "Activity";
    public const string Diagnostics = "Diagnostics";
    public const string Settings = "Settings";

    private static readonly Dictionary<string, NavigationSection> Sections = new(StringComparer.Ordinal)
    {
        [Dashboard] = new(Dashboard, typeof(DashboardPage)),
        [AllFiles] = new(AllFiles, typeof(LibraryPage)),
        [Managed] = new(Managed, typeof(LibraryPage)),
        [Favorites] = new(Favorites, typeof(LibraryPage)),
        [Referenced] = new(Referenced, typeof(SourcesPage)),
        [Collections] = new(Collections, typeof(CollectionsPage)),
        [Tags] = new(Tags, typeof(TagsPage)),
        [Recent] = new(Recent, typeof(LibraryPage)),
        [Duplicates] = new(Duplicates, typeof(DuplicatesPage)),
        [Integrity] = new(Integrity, typeof(IntegrityPage)),
        [Tasks] = new(Tasks, typeof(BackgroundTasksPage)),
        [Recovery] = new(Recovery, typeof(RecoveryPage)),
        [Activity] = new(Activity, typeof(ActivityPage)),
        [Diagnostics] = new(Diagnostics, typeof(DiagnosticsPage)),
        [Settings] = new(Settings, typeof(SettingsPage)),
    };

    public static bool TryGet(string key, out NavigationSection section) =>
        Sections.TryGetValue(key, out section!);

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

public enum LibraryScopeKind
{
    Section,
    Collection,
    Tag,
}

/// <summary>What a library page shows: a sidebar section, or one collection or tag.</summary>
public sealed record LibraryScope(LibraryScopeKind Kind, string Section, Guid? Id = null)
{
    private const string CollectionPrefix = "Collection:";
    private const string TagPrefix = "Tag:";

    public static string ForCollection(Guid id) => CollectionPrefix + id.ToString("D");

    public static string ForTag(Guid id) => TagPrefix + id.ToString("D");

    /// <summary>Sidebar section to highlight for scoped views.</summary>
    public string? OwnerSection => Kind switch
    {
        LibraryScopeKind.Collection => NavigationCatalog.Collections,
        LibraryScopeKind.Tag => NavigationCatalog.Tags,
        _ => null,
    };

    /// <summary>Reads a navigation parameter; anything unrecognized means All Files.</summary>
    public static LibraryScope FromParameter(string? parameter)
    {
        if (parameter is not null)
        {
            if (parameter.StartsWith(CollectionPrefix, StringComparison.Ordinal) && Guid.TryParseExact(parameter[CollectionPrefix.Length..], "D", out var c))
            {
                return new LibraryScope(LibraryScopeKind.Collection, NavigationCatalog.Collections, c);
            }

            if (parameter.StartsWith(TagPrefix, StringComparison.Ordinal) && Guid.TryParseExact(parameter[TagPrefix.Length..], "D", out var t))
            {
                return new LibraryScope(LibraryScopeKind.Tag, NavigationCatalog.Tags, t);
            }
        }

        return new LibraryScope(LibraryScopeKind.Section, parameter is NavigationCatalog.Managed or NavigationCatalog.Favorites or NavigationCatalog.Recent ? parameter : NavigationCatalog.AllFiles);
    }
}
