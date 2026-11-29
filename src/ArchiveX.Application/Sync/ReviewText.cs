using System.Globalization;
using System.Text;

namespace ArchiveX.Application.Sync;

/// <summary>
/// RA-03: the text the import review shows for a whole record (a new item, tag or collection, a tag or collection definition, the
/// details of an item without a copy here). One line per field Apply writes, <c>Key: value</c>, with a fixed English key the review
/// page translates. Values are complete (never shortened here). A line break inside a value is followed by four spaces, so a
/// continuation line can never look like another field (a description cannot fake a "Tags:" line).
/// </summary>
public static class ReviewText
{
    public const string Name = "Name";
    public const string Color = "Color";
    public const string Parent = "Parent";
    public const string Description = "Description";
    public const string Filter = "Filter";
    public const string Favorite = "Favorite";
    public const string Tags = "Tags";
    public const string Collections = "Collections";
    public const string Size = "Size";
    public const string Added = "Added";
    public const string Location = "Location";
    public const string Media = "Media";
    public const string Text = "Text";

    /// <summary>Every key, in the order they are written.</summary>
    public static IReadOnlyList<string> Keys { get; } = [Name, Color, Parent, Description, Filter, Favorite, Tags, Collections, Size, Added, Location, Media, Text];

    private const string Continuation = "\n    ";

    /// <summary>The lines joined; null lines are left out.</summary>
    public static string Join(IEnumerable<string?> lines) => string.Join('\n', lines.Where(l => l is not null));

    /// <summary>One field line; null when <paramref name="value"/> is null.</summary>
    public static string? Line(string key, string? value) => value is null ? null : key + ": " + Indent(value);

    /// <summary>Line breaks (CR, LF, CRLF, NEL, LS, PS) inside a value become a break followed by four spaces.</summary>
    public static string Indent(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.AsSpan().IndexOfAny('\r', '\n') < 0 && value.AsSpan().IndexOfAny('\u0085', '\u2028', '\u2029') < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 16);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\r' && i + 1 < value.Length && value[i + 1] == '\n')
            {
                i++;
                sb.Append(Continuation);
            }
            else if (c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
            {
                sb.Append(Continuation);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>Splits a review text into (key, value) lines; a line that is not a known field line has a null key.</summary>
    public static IEnumerable<(string? Key, string Value)> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var line in text.Split('\n'))
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0 && Keys.Contains(line[..colon], StringComparer.Ordinal))
            {
                yield return (line[..colon], line[(colon + 2)..]);
            }
            else
            {
                yield return (null, line);
            }
        }
    }

    internal static string Bytes(long value) => value.ToString(CultureInfo.InvariantCulture) + " B";
}
