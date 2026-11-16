using System.Globalization;

namespace ArchiveX.Domain.Integrity;

/// <summary>
/// A SHA-256 content digest stored as 64 lowercase hexadecimal characters.
/// A hash identifies content; it is not a backup and does not prove a copy exists.
/// </summary>
public readonly record struct ContentHash
{
    /// <summary>Digest length in bytes.</summary>
    public const int ByteLength = 32;

    /// <summary>Digest length in hexadecimal characters.</summary>
    public const int HexLength = ByteLength * 2;

    private readonly string? _value;

    private ContentHash(string value) => _value = value;

    /// <summary>Lowercase hexadecimal digest, or an empty string for <c>default</c>.</summary>
    public string Value => _value ?? string.Empty;

    /// <summary>True for the <c>default</c> value, which represents no hash.</summary>
    public bool IsEmpty => _value is null;

    public static ContentHash FromBytes(ReadOnlySpan<byte> digest)
    {
        if (digest.Length != ByteLength)
        {
            throw new ArgumentException($"A SHA-256 digest must be {ByteLength} bytes, got {digest.Length}.", nameof(digest));
        }

        return new ContentHash(Convert.ToHexStringLower(digest));
    }

    public static bool TryParse(string? text, out ContentHash hash)
    {
        hash = default;
        if (text is null || text.Length != HexLength)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        hash = new ContentHash(text.ToLower(CultureInfo.InvariantCulture));
        return true;
    }

    public static ContentHash Parse(string text) =>
        TryParse(text, out var hash)
            ? hash
            : throw new FormatException("Value is not a 64-character hexadecimal SHA-256 digest.");

    public override string ToString() => Value;
}
