namespace ArchiveX.Plugin;

/// <summary>
/// Metadata of one catalog item as ArchiveX sends it to a plugin. Only basic facts: no path, no folder, no file content, no
/// location (GPS), no description. <see cref="Tags"/> is null unless the user granted <see cref="PluginPermissions.ReadTags"/>.
/// </summary>
/// <param name="Id">The item's stable catalog id. Use it to answer; ids not sent in the request are refused.</param>
/// <param name="Name">Display name (as shown in ArchiveX; may contain any Unicode text).</param>
/// <param name="Extension">Lower-case extension without the dot, or empty.</param>
/// <param name="Kind">ArchiveX's own media category: <c>image</c>, <c>video</c>, <c>audio</c>, <c>document</c>, <c>archive</c> or <c>other</c>.</param>
/// <param name="SizeBytes">Size in bytes.</param>
/// <param name="AddedUtc">When the item entered the catalog.</param>
/// <param name="ModifiedUtc">Last modification time ArchiveX recorded for the file.</param>
/// <param name="IsFavorite">The user's favorite flag.</param>
/// <param name="Tags">Tag names, or null when tag reading is not granted.</param>
public sealed record CatalogItem(
    Guid Id,
    string Name,
    string Extension,
    string Kind,
    long SizeBytes,
    DateTimeOffset AddedUtc,
    DateTimeOffset ModifiedUtc,
    bool IsFavorite,
    IReadOnlyList<string>? Tags);

/// <summary>The labels a classifier assigns to one item. An empty list means "no label".</summary>
/// <param name="ItemId">An id from the request.</param>
/// <param name="Labels">At most <see cref="ClassifierLimits.MaxLabelsPerItem"/> labels of 1 to <see cref="ClassifierLimits.MaxLabelLength"/> characters.</param>
public sealed record ItemLabels(Guid ItemId, IReadOnlyList<string> Labels);

/// <summary>Limits ArchiveX enforces on classifier answers (violations fail the call; nothing of it is stored).</summary>
public static class ClassifierLimits
{
    /// <summary>Items per request (ArchiveX sends at most this many).</summary>
    public const int MaxItemsPerRequest = 500;

    /// <summary>Labels per item.</summary>
    public const int MaxLabelsPerItem = 16;

    /// <summary>Characters per label (after trimming). Control characters are refused.</summary>
    public const int MaxLabelLength = 64;
}

/// <summary>
/// Extension type <see cref="PluginExtensionTypes.MetadataClassifier"/>. Requires <see cref="PluginPermissions.ReadItems"/> and
/// <see cref="PluginPermissions.WriteLabels"/>. ArchiveX runs the classifier only when the user starts a run; it sends the library in
/// pages and stores the answers as this plugin's labels — separately from the user's tags, visible in ArchiveX, removable with the
/// plugin's data. A run's labels replace the previous run's labels only when the whole run succeeded.
/// </summary>
public interface IMetadataClassifier
{
    /// <summary>
    /// Classifies one page of items. Return one entry per item you label (items you skip have no label). Must return within the
    /// request deadline (30 s) and honor <paramref name="cancellationToken"/>.
    /// </summary>
    ValueTask<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken);
}

/// <summary>Facts about an export the user started.</summary>
/// <param name="ItemCount">How many items will be sent in total.</param>
/// <param name="CreatedUtc">When the user started the export.</param>
/// <param name="IncludesTags">Whether <see cref="CatalogItem.Tags"/> is filled (tag reading granted).</param>
public sealed record ExportInfo(long ItemCount, DateTimeOffset CreatedUtc, bool IncludesTags);

/// <summary>Limits ArchiveX enforces on exporter answers.</summary>
public static class ExportLimits
{
    /// <summary>Characters per returned piece of text.</summary>
    public const int MaxChunkChars = 4 * 1024 * 1024;

    /// <summary>Total characters of one export.</summary>
    public const long MaxTotalChars = 256L * 1024 * 1024;
}

/// <summary>
/// Extension type <see cref="PluginExtensionTypes.MetadataExporter"/>. Requires <see cref="PluginPermissions.ReadItems"/> and
/// <see cref="PluginPermissions.WriteExport"/>. The user picks the items and the destination file; ArchiveX sends the items in pages
/// and writes the text the plugin returns (UTF-8) to a temporary file that replaces the destination only when the whole export
/// succeeded. The plugin never learns the destination path and cannot write files outside its data folder.
/// </summary>
public interface IMetadataExporter
{
    /// <summary>Text written first (for example a header line).</summary>
    ValueTask<string> BeginAsync(ExportInfo info, CancellationToken cancellationToken);

    /// <summary>Text for one page of items, in the order received.</summary>
    ValueTask<string> WriteItemsAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken);

    /// <summary>Text written last.</summary>
    ValueTask<string> EndAsync(CancellationToken cancellationToken);
}
