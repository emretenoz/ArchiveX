using System.Globalization;

namespace ArchiveX.Domain.Organization;

/// <summary>A user-defined label. Tag names are unique, compared case-insensitively.</summary>
public sealed record Tag
{
    public const int MaxNameLength = 100;

    public required Guid Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Color as <c>#RRGGBB</c> (uppercase), or null for the default color.</summary>
    public string? Color { get; init; }

    public static string NormalizeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
        {
            throw new ArgumentException($"Tag name must be 1-{MaxNameLength} characters.", nameof(name));
        }

        return Search.UntrustedText.RequireSafeName(trimmed, "tag name", nameof(name));
    }

    /// <summary>Validates and normalizes a <c>#RRGGBB</c> color. Null or empty means "no color".</summary>
    public static string? NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return null;
        }

        var c = color.Trim();
        if (c.Length != 7 || c[0] != '#' || !c.AsSpan(1).ContainsOnlyAsciiHexDigits())
        {
            throw new ArgumentException("Tag color must be in #RRGGBB format.", nameof(color));
        }

        return c.ToUpper(CultureInfo.InvariantCulture);
    }
}

internal static class SpanExtensions
{
    public static bool ContainsOnlyAsciiHexDigits(this ReadOnlySpan<char> span)
    {
        foreach (var ch in span)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
