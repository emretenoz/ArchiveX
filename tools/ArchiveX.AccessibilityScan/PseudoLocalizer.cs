using System.Text;
using System.Text.RegularExpressions;

namespace ArchiveX.Tools;

/// <summary>
/// Phase 18 pseudo-localization (ADR-140, docs/LOCALIZATION.md): turns an English resource value into a longer, accented, bracketed
/// variant — "Add folder…" becomes "⟦Àďď ƒöľďéŕ…·····⟧". A UI text without the brackets did not come from the resources (hard-coded),
/// clipped brackets reveal fixed-width layouts, and the accents catch fonts or code that only handles ASCII. Format placeholders
/// ("{0}", "{1:N0}") and escaped braces stay exactly as they are, so every string.Format call keeps working. Development only: the
/// app never ships a pseudo language.
/// </summary>
public static partial class PseudoLocalizer
{
    public const char Open = '⟦';

    public const char Close = '⟧';

    /// <summary>Text grows by this share (at least 2 characters): Turkish and German often run 30–40 % longer than English.</summary>
    public const double Expansion = 0.4;

    private static readonly Dictionary<char, char> Accents = new()
    {
        ['a'] = 'à', ['b'] = 'ƀ', ['c'] = 'ç', ['d'] = 'ď', ['e'] = 'é', ['f'] = 'ƒ', ['g'] = 'ĝ', ['h'] = 'ĥ', ['i'] = 'î', ['j'] = 'ĵ',
        ['k'] = 'ķ', ['l'] = 'ľ', ['m'] = 'ɱ', ['n'] = 'ñ', ['o'] = 'ö', ['p'] = 'þ', ['q'] = 'ǫ', ['r'] = 'ŕ', ['s'] = 'š', ['t'] = 'ţ',
        ['u'] = 'û', ['v'] = 'ṽ', ['w'] = 'ŵ', ['x'] = 'ẋ', ['y'] = 'ý', ['z'] = 'ž',
        ['A'] = 'À', ['B'] = 'Ɓ', ['C'] = 'Ç', ['D'] = 'Ď', ['E'] = 'É', ['F'] = 'Ƒ', ['G'] = 'Ĝ', ['H'] = 'Ĥ', ['I'] = 'İ', ['J'] = 'Ĵ',
        ['K'] = 'Ķ', ['L'] = 'Ľ', ['M'] = 'Ṁ', ['N'] = 'Ñ', ['O'] = 'Ö', ['P'] = 'Þ', ['Q'] = 'Ǫ', ['R'] = 'Ŕ', ['S'] = 'Š', ['T'] = 'Ţ',
        ['U'] = 'Û', ['V'] = 'Ṽ', ['W'] = 'Ŵ', ['X'] = 'Ẋ', ['Y'] = 'Ý', ['Z'] = 'Ž',
    };

    public static string Transform(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length * 2);
        builder.Append(Open);
        var letters = 0;
        var last = 0;
        foreach (Match token in Protected().Matches(value))
        {
            letters += AppendAccented(builder, value.AsSpan(last, token.Index - last));
            builder.Append(token.Value);
            last = token.Index + token.Length;
        }

        letters += AppendAccented(builder, value.AsSpan(last));
        builder.Append('·', Math.Max(2, (int)Math.Ceiling(letters * Expansion)));
        builder.Append(Close);
        return builder.ToString();
    }

    /// <summary>True when <paramref name="text"/> contains pseudo-localized text (a bracket pair).</summary>
    public static bool IsPseudo(string text) =>
        text is not null && text.Contains(Open, StringComparison.Ordinal) && text.Contains(Close, StringComparison.Ordinal);

    private static int AppendAccented(StringBuilder builder, ReadOnlySpan<char> text)
    {
        var letters = 0;
        foreach (var c in text)
        {
            if (Accents.TryGetValue(c, out var accented))
            {
                builder.Append(accented);
                letters++;
            }
            else
            {
                builder.Append(c);
                letters += char.IsLetter(c) ? 1 : 0;
            }
        }

        return letters;
    }

    /// <summary>Format items ({0}, {1,-8:N0}) and escaped braces ({{ }}): never changed.</summary>
    [GeneratedRegex(@"\{\{|\}\}|\{\d+(?:,-?\d+)?(?::[^{}]*)?\}")]
    private static partial Regex Protected();
}
