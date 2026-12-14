namespace ArchiveX.Application.Settings;

public enum ThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2,
}

public enum LanguagePreference
{
    System = 0,
    English = 1,
    Turkish = 2,
}

/// <summary>
/// User interface preferences stored per Windows user.
/// Library data (items, sources, storage roots) lives in the library database, not here.
/// </summary>
/// <summary>How the library shows its items (Phase 11).</summary>
public enum LibraryLayout
{
    List = 0,
    Grid = 1,
}

public sealed record AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    public LanguagePreference Language { get; init; } = LanguagePreference.System;

    public const int DefaultThumbnailCacheMegabytes = 512;
    public const int MinThumbnailCacheMegabytes = 64;
    public const int MaxThumbnailCacheMegabytes = 16384;

    /// <summary>Size limit of the thumbnail cache (derived data; least recently used entries are removed first).</summary>
    public int ThumbnailCacheMegabytes { get; init; } = DefaultThumbnailCacheMegabytes;

    /// <summary><see cref="ThumbnailCacheMegabytes"/> clamped to the supported range (a hand-edited file may hold anything).</summary>
    /// <summary>Phase 11: list or grid in library views. Added without a schema change: older files load with the default.</summary>
    public LibraryLayout LibraryLayout { get; init; } = LibraryLayout.List;

    /// <summary>Phase 11: the Dashboard "Get started" card; the user can hide it. Older files load with the default (shown).</summary>
    public bool ShowGettingStarted { get; init; } = true;

    /// <summary>
    /// Phase 16: whether LAN transfer may be used at all (ADR-124). Off by default. While off, ArchiveX opens no listening socket and
    /// makes no connection; turning it on opens nothing either — a receiving session is always started by hand and expires.
    /// </summary>
    public bool LanTransferEnabled { get; init; }

    /// <summary>
    /// Phase 20 (ADR-154): power tools — bulk rename, undo/redo of finished operations, operation presets — are shown only when this
    /// is on. Off by default: with it off the interface offers exactly what it offered before Phase 20. Older files load with the default.
    /// </summary>
    public bool AdvancedFeaturesEnabled { get; init; }

    /// <summary>
    /// Phase 20 completion (ADR-169): the user's workspaces and the one in use. Only applied while <see cref="AdvancedFeaturesEnabled"/> is
    /// on. Added without a schema change: older files load with none. Checked by <see cref="WorkspaceRules.Normalize"/> when read.
    /// </summary>
    public IReadOnlyList<WorkspaceDefinition> Workspaces { get; init; } = [];

    public Guid? ActiveWorkspaceId { get; init; }

    /// <summary>
    /// Value equality including the workspace list (a record compares collections by reference, so a settings file read back would never
    /// equal the value that was saved, and <see cref="SettingsService"/> would treat an unchanged list as a change).
    /// </summary>
    public bool Equals(AppSettings? other) =>
        other is not null
        && SchemaVersion == other.SchemaVersion
        && Theme == other.Theme
        && Language == other.Language
        && ThumbnailCacheMegabytes == other.ThumbnailCacheMegabytes
        && LibraryLayout == other.LibraryLayout
        && ShowGettingStarted == other.ShowGettingStarted
        && LanTransferEnabled == other.LanTransferEnabled
        && AdvancedFeaturesEnabled == other.AdvancedFeaturesEnabled
        && ActiveWorkspaceId == other.ActiveWorkspaceId
        && (Workspaces ?? []).SequenceEqual(other.Workspaces ?? []);

    public override int GetHashCode() =>
        HashCode.Combine(HashCode.Combine(SchemaVersion, Theme, Language, ThumbnailCacheMegabytes, LibraryLayout, ShowGettingStarted),
            LanTransferEnabled, AdvancedFeaturesEnabled, ActiveWorkspaceId, (Workspaces ?? []).Count);

    public long ThumbnailCacheLimitBytes() =>
        Math.Clamp(ThumbnailCacheMegabytes, MinThumbnailCacheMegabytes, MaxThumbnailCacheMegabytes) * 1024L * 1024;
}
