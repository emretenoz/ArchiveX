using System.Buffers.Text;
using System.Globalization;
using System.Text;
using ArchiveX.Application.Catalog;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Opaque keyset-pagination cursor: (sort field, direction, last sort value, last id).
/// Keyset paging stays fast at any depth, unlike OFFSET.
/// </summary>
internal sealed record ItemCursor(ItemSortField Sort, bool Descending, string Value, Guid Id)
{
    /// <summary>The sort value typed as SQLite compares it (text, integer or real).</summary>
    public object SqlValue => Sort switch
    {
        ItemSortField.Name => Value,
        ItemSortField.Relevance => double.Parse(Value, NumberStyles.Float, CultureInfo.InvariantCulture),
        _ => long.Parse(Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
    };

    public string Encode()
    {
        var raw = string.Join('|',
            ((int)Sort).ToString(CultureInfo.InvariantCulture),
            Descending ? "1" : "0",
            Id.ToString("N"),
            Value);
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    /// <param name="effectiveSort">The sort the query actually runs with (Relevance without text runs as Name).</param>
    public static ItemCursor Decode(string cursor, ItemQuery query, ItemSortField effectiveSort)
    {
        try
        {
            var raw = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
            var parts = raw.Split('|', 4);
            if (parts.Length != 4)
            {
                throw new FormatException();
            }

            var parsed = new ItemCursor(
                (ItemSortField)int.Parse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture),
                parts[1] == "1",
                parts[3],
                Guid.ParseExact(parts[2], "N"));

            if (parsed.Sort != effectiveSort || parsed.Descending != query.Descending)
            {
                throw new ArgumentException("The cursor belongs to a query with a different sort order.", nameof(query));
            }

            _ = parsed.SqlValue; // validates the number format
            return parsed;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ArgumentException("The paging cursor is invalid.", nameof(query), ex);
        }
    }
}
