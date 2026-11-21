namespace ArchiveX.Plugin;

/// <summary>
/// The version of the plugin contract this assembly defines (docs/PLUGIN_SDK.md §3, ADR-128).
/// <list type="bullet">
/// <item><b>Major</b> changes when anything a plugin may rely on changes incompatibly (a member removed or changed, a behavior
/// changed). A host refuses plugins built for another major, with an explanation.</item>
/// <item><b>Minor</b> changes when something is added (a new optional extension type, a new permission, a new member with a
/// default). A plugin declares the lowest minor it needs; a host with an older minor refuses it, a newer one accepts it.</item>
/// </list>
/// A plugin states its range in its manifest (<c>"contract": "1.0"</c> = major 1, minor 0 or later).
/// </summary>
public static class PluginContract
{
    /// <summary>Contract major version implemented by this assembly.</summary>
    public const int Major = 1;

    /// <summary>Contract minor version implemented by this assembly.</summary>
    public const int Minor = 0;

    /// <summary><c>Major.Minor</c> as text.</summary>
    public static string Version => $"{Major}.{Minor}";
}

/// <summary>
/// Extension types a plugin can implement. Each one is declared in the manifest (<c>extensions</c>) and implemented by the entry
/// type; the host refuses a plugin whose entry type does not implement what it declares.
/// </summary>
public static class PluginExtensionTypes
{
    /// <summary><see cref="IMetadataClassifier"/>: derives labels from item metadata; ArchiveX stores them as plugin labels.</summary>
    public const string MetadataClassifier = "metadataClassifier";

    /// <summary><see cref="IMetadataExporter"/>: turns item metadata into a text export the user saves to a file of their choice.</summary>
    public const string MetadataExporter = "metadataExporter";
}

/// <summary>
/// Permissions a plugin can request (docs/PLUGIN_SECURITY.md §4). ArchiveX checks every call against what the manifest declares
/// AND what the user granted, in the ArchiveX process (the plugin never decides). There is no "full access" permission, no
/// file-content, path, location (GPS), network or database permission in contract 1.x.
/// </summary>
public static class PluginPermissions
{
    /// <summary>Receive basic metadata of the items ArchiveX sends: id, name, extension, kind, size, dates, favorite flag.</summary>
    public const string ReadItems = "catalog.items.read";

    /// <summary>Additionally receive the names of the tags on those items.</summary>
    public const string ReadTags = "catalog.tags.read";

    /// <summary>Return labels that ArchiveX stores as this plugin's labels (never core tags, never file changes).</summary>
    public const string WriteLabels = "labels.write";

    /// <summary>Return export text that ArchiveX writes to a file the user picked (the plugin never sees the path).</summary>
    public const string WriteExport = "export.write";
}
