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
    public string Encode()
    {
        var raw = string.Join('|',
            ((int)Sort).ToString(CultureInfo.InvariantCulture),
            Descending ? "1" : "0",
            Id.ToString("N"),
            Value);
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static ItemCursor Decode(string cursor, ItemQuery query)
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

            if (parsed.Sort != query.Sort || parsed.Descending != query.Descending)
            {
                throw new ArgumentException("The cursor belongs to a query with a different sort order.", nameof(query));
            }

            if (parsed.Sort != ItemSortField.Name)
            {
                _ = long.Parse(parsed.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            }

            return parsed;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ArgumentException("The paging cursor is invalid.", nameof(query), ex);
        }
    }
}
