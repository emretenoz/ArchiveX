using ArchiveX.Domain.Organization;
using ArchiveX.Domain.Search;

namespace ArchiveX.Domain.Tests;

/// <summary>
/// Phase 9 security regression suite: control and text-direction characters in names and displayed values. Special characters
/// are built from code points in code, so this source file itself contains no invisible bidi controls ("Trojan Source").
/// </summary>
public class UntrustedTextTests
{
    private static readonly string Rlo = ((char)0x202E).ToString();     // RIGHT-TO-LEFT OVERRIDE
    private static readonly string Lre = ((char)0x202A).ToString();     // LEFT-TO-RIGHT EMBEDDING
    private static readonly string Pdf = ((char)0x202C).ToString();     // POP DIRECTIONAL FORMATTING
    private static readonly string Lri = ((char)0x2066).ToString();     // LEFT-TO-RIGHT ISOLATE
    private static readonly string Rli = ((char)0x2067).ToString();     // RIGHT-TO-LEFT ISOLATE
    private static readonly string Pdi = ((char)0x2069).ToString();     // POP DIRECTIONAL ISOLATE
    private static readonly string R = UntrustedText.Replacement.ToString();

    public static TheoryData<string, string> UnsafeSamples() => new()
    {
        { "invoice" + Rlo + "fdp.exe", "invoice" + R + "fdp.exe" },
        { "a" + Lre + "b" + Pdf + "c", "a" + R + "b" + R + "c" },
        { "x" + Lri + "y" + Pdi, "x" + R + "y" + R },
        { "bell" + (char)7 + "tab" + (char)9 + "nl" + (char)10, "bell" + R + "tab" + R + "nl" + R },
        { "c1" + (char)0x85 + "x", "c1" + R + "x" },
        { "half" + (char)0xD800 + "surrogate", "half" + R + "surrogate" },
        { "low" + (char)0xDC00 + "only", "low" + R + "only" },
    };

    [Theory]
    [MemberData(nameof(UnsafeSamples))]
    public void Unsafe_characters_become_visible_replacements(string input, string expected)
    {
        Assert.True(UntrustedText.HasUnsafeCharacters(input));
        Assert.Equal(expected, UntrustedText.ForDisplay(input));
    }

    public static TheoryData<string> OrdinarySamples() => new()
    {
        "Fotoğraflar İstanbul ışık",
        "שלום עולם",                                       // Hebrew: right-to-left text is fine
        "مرحبا" + (char)0x200F + "بالعالم",               // Arabic with RLM (a mark, not an override)
        char.ConvertFromUtf32(0x1F468) + (char)0x200D + char.ConvertFromUtf32(0x1F469) + " family", // ZWJ emoji sequence
        string.Empty,
    };

    [Theory]
    [MemberData(nameof(OrdinarySamples))]
    public void Ordinary_text_is_returned_unchanged(string input)
    {
        Assert.False(UntrustedText.HasUnsafeCharacters(input));
        Assert.Same(input, UntrustedText.ForDisplay(input));
    }

    [Fact]
    public void Display_values_are_bounded_without_splitting_surrogate_pairs()
    {
        var huge = new string('a', 2_000_000);
        var shown = UntrustedText.ForDisplay(huge);
        Assert.Equal(UntrustedText.DefaultDisplayLength, shown.Length);
        Assert.EndsWith("…", shown, StringComparison.Ordinal);

        var smile = char.ConvertFromUtf32(0x1F600);
        var emoji = string.Concat(Enumerable.Repeat(smile, 10)); // 20 UTF-16 units
        Assert.Equal(smile + smile + "…", UntrustedText.ForDisplay(emoji, 5));
        Assert.Equal(string.Empty, UntrustedText.ForDisplay(null));
    }

    public static TheoryData<string> UnsafeNames() => new()
    {
        "tatil" + Rlo,
        "a" + (char)0 + "b",
        "line" + (char)10 + "break",
        "x" + Rli + "y",
    };

    [Theory]
    [MemberData(nameof(UnsafeNames))]
    public void Tag_and_collection_names_refuse_unsafe_characters(string name)
    {
        Assert.Throws<ArgumentException>(() => Tag.NormalizeName(name));
        Assert.Throws<ArgumentException>(() => LibraryCollection.NormalizeName(name));
    }

    [Theory]
    [InlineData("önemli")]
    [InlineData("עבודה")]
    [InlineData("2026 / Q4")]
    public void Ordinary_tag_and_collection_names_are_accepted(string name)
    {
        Assert.Equal(name, Tag.NormalizeName(name));
        Assert.Equal(name, LibraryCollection.NormalizeName(name));
    }

    /// <summary>
    /// RA-03 residual: for review screens, invisible formatting characters become visible too, so two values that differ only by them
    /// do not look the same; everything ForDisplay does still applies.
    /// </summary>
    [Theory]
    [InlineData(0x200B)] // ZERO WIDTH SPACE
    [InlineData(0x200C)] // ZERO WIDTH NON-JOINER
    [InlineData(0x200D)] // ZERO WIDTH JOINER
    [InlineData(0x2060)] // WORD JOINER
    [InlineData(0xFEFF)] // BYTE ORDER MARK
    [InlineData(0x200E)] // LEFT-TO-RIGHT MARK
    [InlineData(0x00AD)] // SOFT HYPHEN
    [InlineData(0xE0041)] // TAG LATIN CAPITAL LETTER A (a surrogate pair)
    public void Review_text_makes_invisible_formatting_characters_visible(int codePoint)
    {
        var input = "ab" + char.ConvertFromUtf32(codePoint) + "c";
        Assert.Equal("ab" + R + "c", UntrustedText.ForReview(input));
        Assert.Equal("ab", UntrustedText.ForDisplay("ab")); // ordinary text is unchanged by both
    }

    [Fact]
    public void Review_text_keeps_ordinary_text_and_applies_the_display_rules()
    {
        Assert.Equal("Fotoğraf 😀 עבודה", UntrustedText.ForReview("Fotoğraf 😀 עבודה"));
        Assert.Equal("invoice" + R + "fdp.exe", UntrustedText.ForReview("invoice" + Rlo + "fdp.exe"));
        Assert.Equal("abc…", UntrustedText.ForReview("abcdef", 4));
        Assert.Equal(string.Empty, UntrustedText.ForReview(null));
    }
}
