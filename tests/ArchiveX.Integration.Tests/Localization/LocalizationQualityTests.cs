using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ArchiveX.Tools;

namespace ArchiveX.Integration.Tests.Localization;

/// <summary>
/// Phase 18 localization checks beyond key parity (LocalizationResourceTests): format items with their alignment and format
/// strings, formatting safety, invisible characters, keys built in code, Turkish casing, terminology and pseudo-localization.
/// </summary>
public partial class LocalizationQualityTests
{
    private static readonly string StringsRoot = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App", "Strings");

    public static readonly string[] Languages = ["en-US", "tr-TR"];

    /// <summary>Values that are the same word in both languages (brand, language names, standards).</summary>
    private static readonly HashSet<string> SameInBothLanguages = new(StringComparer.Ordinal)
    {
        "App_TitleText.Text", "JobPriority_Normal", "Media_TakenOffset", "Settings_AboutOsLabel.Text", "Settings_LanguageEnglish.Content",
        "Settings_LanguageTurkish.Content", "TakenSource_ExifOriginal", "TakenSource_Iptc", "TakenSource_Xmp", "A11y_ItemRow",
        // ADR-165: names of Windows folders, written the same on every system.
        "Exclusions_Windows", "Exclusions_ProgramFiles", "Exclusions_ProgramData",
    };

    internal static Dictionary<string, string> Load(string language) =>
        XDocument.Load(Path.Combine(StringsRoot, language, "Resources.resw"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);

    [Fact]
    public void Format_items_match_exactly_including_alignment_and_format_strings()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");
        var mismatches = en.Where(kv => !FormatItems().Matches(kv.Value).Select(m => m.Value).Order(StringComparer.Ordinal)
                .SequenceEqual(FormatItems().Matches(tr[kv.Key]).Select(m => m.Value).Order(StringComparer.Ordinal)))
            .Select(kv => kv.Key)
            .ToArray();

        Assert.True(mismatches.Length == 0, "Format items differ: " + string.Join(", ", mismatches));
    }

    [Theory]
    [MemberData(nameof(LanguageData))]
    public void Every_value_with_format_items_formats_without_errors(string language)
    {
        // Long arguments with braces, quotes and right-to-left text: a translation must survive any argument.
        object[] args = [.. Enumerable.Range(0, 10).Select(i => (object)("arg" + i + " {x} \"q\" א " + new string('w', 200)))];
        var failures = new List<string>();
        foreach (var (key, value) in Load(language).Where(kv => kv.Value.Contains('{', StringComparison.Ordinal)))
        {
            try
            {
                _ = string.Format(CultureInfo.GetCultureInfo(language), value, NumericArgsFor(value, args));
            }
            catch (FormatException ex)
            {
                failures.Add($"{key}: {ex.Message}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    [Theory]
    [MemberData(nameof(LanguageData))]
    public void No_value_contains_invisible_or_direction_changing_characters(string language)
    {
        var bad = Load(language)
            .Where(kv => kv.Value.Any(c => (char.IsControl(c) && c is not '\n' and not '\r' and not '\t')
                || c is '​' or '‌' or '‍' or '⁠' or '﻿'
                || c is >= '‪' and <= '‮' || c is >= '⁦' and <= '⁩' || c is '‎' or '‏' or '؜'))
            .Select(kv => kv.Key)
            .ToArray();

        Assert.Empty(bad);
    }

    [Fact]
    public void Line_breaks_match_between_languages()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");
        var bad = en.Where(kv => kv.Value.Count(c => c == '\n') != tr[kv.Key].Count(c => c == '\n')).Select(kv => kv.Key).ToArray();

        Assert.Empty(bad);
    }

    [Fact]
    public void Turkish_values_are_translated()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");
        var same = en.Where(kv => kv.Value == tr[kv.Key] && LettersRun().IsMatch(kv.Value) && !SameInBothLanguages.Contains(kv.Key))
            .Select(kv => kv.Key)
            .ToArray();

        Assert.True(same.Length == 0, "Untranslated (same as English): " + string.Join(", ", same));
    }

    [Fact]
    public void Turkish_text_uses_dotted_capital_I_where_Turkish_spelling_needs_it()
    {
        // "Iptal" / "Içe" are typical mistakes when Turkish text is capitalized with invariant rules ("iptal" → "İptal").
        var tr = Load("tr-TR");
        var bad = tr.Where(kv => WrongCapitalI().IsMatch(kv.Value)).Select(kv => kv.Key + "=" + kv.Value).ToArray();

        Assert.Empty(bad);
    }

    [Fact]
    public void Turkish_terminology_is_consistent()
    {
        // Glossary (docs/LOCALIZATION.md §Terminology): the same English term always uses the same Turkish word.
        var tr = Load("tr-TR");
        var culture = CultureInfo.GetCultureInfo("tr-TR");
        string[] avoided = ["sık kullanılan", "aygıt", "eklenti modülü"];
        var bad = tr.Where(kv => avoided.Any(a => culture.TextInfo.ToLower(kv.Value).Contains(a, StringComparison.Ordinal)))
            .Select(kv => kv.Key)
            .ToArray();

        Assert.True(bad.Length == 0, "Use the glossary term (favori, cihaz, eklenti): " + string.Join(", ", bad));
    }

    [Fact]
    public void Every_string_key_used_by_the_presentation_layer_exists()
    {
        var keys = Load("en-US").Keys.ToHashSet(StringComparer.Ordinal);
        var code = Directory.GetFiles(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.Presentation"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        var used = code.SelectMany(f => CodeKey().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)).Distinct().ToList();

        Assert.True(used.Count > 100, "the scan found too few keys: " + used.Count);
        var missing = used.Where(k => !keys.Contains(k)).ToArray();
        Assert.True(missing.Length == 0, "Missing keys: " + string.Join(", ", missing));
    }

    [Fact]
    public void Tag_color_names_exist()
    {
        var keys = Load("tr-TR").Keys.ToHashSet(StringComparer.Ordinal);
        string[] colors = ["Red", "Orange", "Yellow", "Green", "Teal", "Blue", "Purple", "Pink", "Gray"];

        Assert.All(colors, c => Assert.Contains("Tags_Color" + c, keys));
    }

    [Fact]
    public void Accessible_names_are_localized_not_copied()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");
        var names = en.Keys.Where(k => k.EndsWith("AutomationProperties.Name", StringComparison.Ordinal)).ToList();

        Assert.True(names.Count > 100);
        Assert.All(names, k => Assert.NotEqual(en[k], tr[k]));
    }

    // ----- pseudo-localization (ADR-140) -----

    [Theory]
    [InlineData("Add folder…")]
    [InlineData("{0} item(s) added to favorites.")]
    [InlineData("{0:N0} × {1:N0} px")]
    [InlineData("Use {{braces}} and {1,-8:N0}")]
    public void Pseudo_text_keeps_format_items_and_is_marked_and_longer(string english)
    {
        var pseudo = PseudoLocalizer.Transform(english);

        Assert.True(PseudoLocalizer.IsPseudo(pseudo));
        Assert.StartsWith(PseudoLocalizer.Open.ToString(), pseudo, StringComparison.Ordinal);
        Assert.EndsWith(PseudoLocalizer.Close.ToString(), pseudo, StringComparison.Ordinal);
        Assert.Equal(FormatItems().Matches(english).Select(m => m.Value), FormatItems().Matches(pseudo).Select(m => m.Value));
        // Padding grows with the translatable letters (format items expand at run time anyway).
        var letters = FormatItems().Replace(english, string.Empty).Count(char.IsLetter);
        Assert.True(pseudo.Count(c => c == '·') >= Math.Max(2, letters * PseudoLocalizer.Expansion), $"'{pseudo}' is not expanded enough");
        Assert.DoesNotContain("Add", pseudo, StringComparison.Ordinal); // letters are accented
    }

    [Fact]
    public void Every_resource_survives_pseudo_localization()
    {
        object[] args = [.. Enumerable.Range(0, 10).Select(i => (object)("argument-" + i))];
        var failures = new List<string>();
        foreach (var (key, value) in Load("en-US"))
        {
            var pseudo = PseudoLocalizer.Transform(value);
            if (!PseudoLocalizer.IsPseudo(pseudo))
            {
                failures.Add(key + ": not marked");
            }

            if (value.Contains('{', StringComparison.Ordinal))
            {
                try
                {
                    var formatted = string.Format(CultureInfo.InvariantCulture, pseudo, NumericArgsFor(value, args));
                    if (FormatItems().IsMatch(value) && !formatted.Contains("argument-", StringComparison.Ordinal) && !formatted.Any(char.IsDigit))
                    {
                        failures.Add(key + ": arguments lost");
                    }
                }
                catch (FormatException ex)
                {
                    failures.Add(key + ": " + ex.Message);
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("; ", failures));
    }

    [Fact]
    public void Plain_text_is_not_pseudo()
    {
        Assert.False(PseudoLocalizer.IsPseudo("synthetic-note-01.txt"));
        Assert.False(PseudoLocalizer.IsPseudo(string.Empty));
    }

    public static TheoryData<string> LanguageData() => [.. Languages];

    /// <summary>Numbers for items with a numeric format string ("{0:N0}"), text otherwise.</summary>
    private static object[] NumericArgsFor(string value, object[] text)
    {
        var args = (object[])text.Clone();
        foreach (Match m in FormatItems().Matches(value))
        {
            var index = int.Parse(m.Groups["index"].Value, CultureInfo.InvariantCulture);
            if (m.Groups["format"].Success)
            {
                args[index] = 12345.678;
            }
        }

        return args;
    }

    [GeneratedRegex(@"\{(?<index>\d+)(?:,-?\d+)?(?::(?<format>[^{}]*))?\}")]
    private static partial Regex FormatItems();

    [GeneratedRegex(@"\p{L}{3,}")]
    private static partial Regex LettersRun();

    [GeneratedRegex(@"\bI(ptal|çe|çin|şle|sim|zin|leri|lk|stek|nd|ncele|şaret)")]
    private static partial Regex WrongCapitalI();

    [GeneratedRegex("""(?:GetString|Format)\("([A-Za-z0-9_]+)"[,)]""")]
    private static partial Regex CodeKey();
}
