namespace ArchiveX.App.Navigation;

/// <summary>
/// Sidebar destinations. The key is always passed as the navigation parameter, so one page type can serve several sections
/// (All Files / Managed Archive / Favorites / Recent) and back navigation restores the selection. ArchiveX.App maps keys to
/// pages (<c>NavigationCatalog</c>).
/// </summary>
public static class NavigationKeys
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
    public const string Trash = "Trash"; // Check #2 (CHECK2-001)
    public const string Automation = "Automation";
    public const string DeviceSync = "DeviceSync";
    public const string Plugins = "Plugins";
    public const string Integrity = "Integrity";
    public const string Tasks = "Tasks";
    public const string Operations = "Operations"; // Phase 19
    public const string Recovery = "Recovery";
    public const string Activity = "Activity";
    public const string Diagnostics = "Diagnostics";
    public const string Settings = "Settings";

    /// <summary>Phase 20 completion (ADR-169): the sections of the navigation pane in the order the pane shows them (Settings is separate).</summary>
    public static IReadOnlyList<string> PaneOrder { get; } =
    [
        Dashboard, AllFiles, Managed, Favorites, Referenced, Collections, Tags, Recent, Duplicates, Trash, Automation, DeviceSync, Plugins,
        Integrity, Tasks, Operations, Recovery, Activity, Diagnostics,
    ];

    /// <summary>Sections a workspace may never hide: the way home and the way to turn workspaces off again.</summary>
    public static bool IsAlwaysShown(string key) => key is Dashboard or Settings;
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

    /// <summary>The navigation parameter that shows this scope again.</summary>
    public string Parameter => Kind switch
    {
        LibraryScopeKind.Collection when Id is { } c => ForCollection(c),
        LibraryScopeKind.Tag when Id is { } t => ForTag(t),
        _ => Section,
    };

    /// <summary>Sidebar section to highlight for scoped views.</summary>
    public string? OwnerSection => Kind switch
    {
        LibraryScopeKind.Collection => NavigationKeys.Collections,
        LibraryScopeKind.Tag => NavigationKeys.Tags,
        _ => null,
    };

    /// <summary>Reads a navigation parameter; anything unrecognized means All Files.</summary>
    public static LibraryScope FromParameter(string? parameter)
    {
        if (parameter is not null)
        {
            if (parameter.StartsWith(CollectionPrefix, StringComparison.Ordinal) && Guid.TryParseExact(parameter[CollectionPrefix.Length..], "D", out var c))
            {
                return new LibraryScope(LibraryScopeKind.Collection, NavigationKeys.Collections, c);
            }

            if (parameter.StartsWith(TagPrefix, StringComparison.Ordinal) && Guid.TryParseExact(parameter[TagPrefix.Length..], "D", out var t))
            {
                return new LibraryScope(LibraryScopeKind.Tag, NavigationKeys.Tags, t);
            }
        }

        return new LibraryScope(LibraryScopeKind.Section, parameter is NavigationKeys.Managed or NavigationKeys.Favorites or NavigationKeys.Recent ? parameter : NavigationKeys.AllFiles);
    }
}
