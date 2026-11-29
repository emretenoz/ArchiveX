using System.Globalization;
using System.Text;

namespace ArchiveX.Domain.Search;

/// <summary>
/// Rules for text that comes from files or users (file names, tags, collection names, descriptions, extracted metadata).
/// <para>
/// <b>Stored names</b> typed by the user (tags, collections, item names) may not contain control characters (C0/C1) or the
/// explicit bidirectional embedding/override/isolate controls (U+202A–U+202E, U+2066–U+2069): those make text display in an
/// order different from its content ("invoice[U+202E]fdp.exe" shows as "invoiceexe.pdf"). Ordinary right-to-left text and the
/// LRM/RLM/ALM marks stay allowed.
/// </para>
/// <para>
/// <b>Display</b> of text ArchiveX did not choose (file names on disk can contain bidi controls) goes through
/// <see cref="ForDisplay"/>: such characters become a visible U+FFFD and very long values are shortened, so the UI never
/// reorders a name or freezes on a megabyte-long metadata field. Unpaired surrogates (malformed UTF-16) become U+FFFD too.
/// </para>
/// </summary>
public static class UntrustedText
{
    public const char Replacement = (char)0xFFFD;

    /// <summary>Default cap for a single displayed value (characters).</summary>
    public const int DefaultDisplayLength = 1024;

    /// <summary>True for the explicit bidirectional formatting controls that can disguise text.</summary>
    public static bool IsBidiControl(char c) => c is >= (char)0x202A and <= (char)0x202E or >= (char)0x2066 and <= (char)0x2069;

    /// <summary>True when <paramref name="text"/> contains a control character or a bidi embedding/override/isolate control.</summary>
    public static bool HasUnsafeCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsControl(c) || IsBidiControl(c))
            {
                return true;
            }

            if (char.IsHighSurrogate(c) ? i + 1 >= text.Length || !char.IsLowSurrogate(text[++i]) : char.IsLowSurrogate(c))
            {
                return true; // malformed UTF-16
            }
        }

        return false;
    }

    /// <summary>
    /// <paramref name="text"/> safe to show: control and bidi-control characters and unpaired surrogates replaced by U+FFFD,
    /// shortened to <paramref name="maxLength"/> characters (with an ellipsis). Null becomes an empty string.
    /// </summary>
    public static string ForDisplay(string? text, int maxLength = DefaultDisplayLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (!HasUnsafeCharacters(text) && text.Length <= maxLength)
        {
            return text; // the common case allocates nothing
        }

        // Room for the ellipsis is kept only when the text does not fit.
        var budget = text.Length > maxLength ? maxLength - 1 : maxLength;
        var sb = new StringBuilder(Math.Min(text.Length, maxLength));
        var i = 0;
        for (; i < text.Length; i++)
        {
            var c = text[i];
            var pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            if (sb.Length + (pair ? 2 : 1) > budget)
            {
                break;
            }

            if (pair)
            {
                sb.Append(c).Append(text[++i]);
            }
            else
            {
                sb.Append(char.IsSurrogate(c) || char.IsControl(c) || IsBidiControl(c) ? Replacement : c);
            }
        }

        if (i < text.Length)
        {
            sb.Append('…');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Like <see cref="ForDisplay"/>, and invisible formatting characters (Unicode category Cf: zero-width space/joiners, word joiner,
    /// byte order mark, LRM/RLM/ALM, soft hyphen, tag characters) also become a visible U+FFFD. For screens where the user decides by
    /// comparing two values (the sync review): two values that differ only by such a character must not look the same.
    /// </summary>
    public static string ForReview(string? text, int maxLength = DefaultDisplayLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            var invisible = text[i] >= (char)0xAD && CharUnicodeInfo.GetUnicodeCategory(text, i) == UnicodeCategory.Format; // U+00AD: the first Cf
            if (invisible && sb is null)
            {
                sb = new StringBuilder(text.Length).Append(text, 0, i);
            }

            if (invisible)
            {
                sb!.Append(Replacement);
            }
            else if (sb is not null)
            {
                sb.Append(text[i]);
                if (pair)
                {
                    sb.Append(text[i + 1]);
                }
            }

            if (pair)
            {
                i++;
            }
        }

        return ForDisplay(sb?.ToString() ?? text, maxLength);
    }

    /// <summary>Throws <see cref="ArgumentException"/> when a user-entered name contains unsafe characters.</summary>
    public static string RequireSafeName(string name, string what, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (HasUnsafeCharacters(name))
        {
            throw new ArgumentException(
                string.Create(CultureInfo.InvariantCulture, $"The {what} contains control or text-direction override characters."), parameterName);
        }

        return name;
    }
}
