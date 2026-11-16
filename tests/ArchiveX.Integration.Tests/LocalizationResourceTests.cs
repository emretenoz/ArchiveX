using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ArchiveX.Integration.Tests;

/// <summary>Keeps the English and Turkish resource files complete and consistent.</summary>
public partial class LocalizationResourceTests
{
    private static readonly string StringsRoot = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App", "Strings");

    private static Dictionary<string, string> Load(string language) =>
        XDocument.Load(Path.Combine(StringsRoot, language, "Resources.resw"))
            .Root!.Elements("data")
            .ToDictionary(e => e.Attribute("name")!.Value, e => e.Element("value")?.Value ?? string.Empty, StringComparer.Ordinal);

    [Fact]
    public void English_and_Turkish_have_identical_keys()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");

        Assert.Empty(en.Keys.Except(tr.Keys));
        Assert.Empty(tr.Keys.Except(en.Keys));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void No_value_is_empty(string language)
    {
        var empty = Load(language).Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key);
        Assert.Empty(empty);
    }

    [Fact]
    public void Format_placeholders_match_between_languages()
    {
        var en = Load("en-US");
        var tr = Load("tr-TR");

        foreach (var (key, value) in en)
        {
            var enPlaceholders = Placeholders().Matches(value).Select(m => m.Value).Order(StringComparer.Ordinal);
            var trPlaceholders = Placeholders().Matches(tr[key]).Select(m => m.Value).Order(StringComparer.Ordinal);
            Assert.True(enPlaceholders.SequenceEqual(trPlaceholders), $"Placeholder mismatch in '{key}'.");
        }
    }

    [Fact]
    public void Every_xUid_in_xaml_has_at_least_one_resource_entry()
    {
        var keys = Load("en-US").Keys.Select(k => k.Split('.')[0]).ToHashSet(StringComparer.Ordinal);
        var xamlFiles = Directory.GetFiles(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App"), "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

        var missing = xamlFiles
            .SelectMany(f => XUid().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Where(uid => !keys.Contains(uid))
            .Distinct()
            .ToArray();

        Assert.Empty(missing);
    }

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex Placeholders();

    [GeneratedRegex("x:Uid=\"([^\"]+)\"")]
    private static partial Regex XUid();
}
