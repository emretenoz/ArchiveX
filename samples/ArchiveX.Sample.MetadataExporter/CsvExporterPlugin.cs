using System.Globalization;
using System.Text;
using ArchiveX.Plugin;

namespace ArchiveX.Sample.MetadataExporter;

/// <summary>
/// Writes the items ArchiveX sends as CSV (RFC 4180: comma separator, CRLF line ends, fields with a comma, quote or line break are
/// quoted, quotes doubled). Cells that a spreadsheet would read as a formula (starting with <c>= + - @</c>, tab or CR) are prefixed with
/// an apostrophe, so opening the export cannot run a formula hidden in a file name. A <c>tags</c> column (names joined with <c>;</c>) is
/// present only when the user granted the optional tag permission.
/// </summary>
public sealed class CsvExporterPlugin : IArchiveXPlugin, IMetadataExporter
{
    private bool _tags;

    public ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _tags = context.GrantedPermissions.Contains(PluginPermissions.ReadTags);
        return ValueTask.CompletedTask;
    }

    public ValueTask<string> BeginAsync(ExportInfo info, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(info);
        _tags &= info.IncludesTags;
        return ValueTask.FromResult(Header(_tags));
    }

    public ValueTask<string> WriteItemsAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        var sb = new StringBuilder(items.Count * 96);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(Row(item, _tags));
        }

        return ValueTask.FromResult(sb.ToString());
    }

    public ValueTask<string> EndAsync(CancellationToken cancellationToken) => ValueTask.FromResult(string.Empty);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static string Header(bool tags) => "id,name,extension,kind,size_bytes,added_utc,modified_utc,favorite" + (tags ? ",tags" : string.Empty) + "\r\n";

    public static string Row(CatalogItem item, bool tags)
    {
        ArgumentNullException.ThrowIfNull(item);
        var fields = new List<string>(9)
        {
            item.Id.ToString("D"),
            Cell(item.Name),
            Cell(item.Extension),
            item.Kind,
            item.SizeBytes.ToString(CultureInfo.InvariantCulture),
            item.AddedUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            item.ModifiedUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            item.IsFavorite ? "true" : "false",
        };
        if (tags)
        {
            fields.Add(Cell(string.Join(';', item.Tags ?? [])));
        }

        return string.Join(',', fields) + "\r\n";
    }

    public static string Cell(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}
