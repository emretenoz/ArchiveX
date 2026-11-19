using System.Text.RegularExpressions;

namespace ArchiveX.Integration.Tests;

/// <summary>
/// Phase 13.2: rules for XAML bindings that a compiler does not check. Found in the real-app walk: an image bound through an x:Bind
/// function (<c>Source="{x:Bind services:Ui.Image(X)}"</c>) kept the previous picture when X became null, because the generated code
/// skips the function call for a null argument (details pane, recycled list/grid rows, preview poster).
/// </summary>
public partial class XamlBindingRulesTests
{
    [GeneratedRegex("""<Image\b[^>]*\bSource="\{x:Bind\s+[A-Za-z_]+:[A-Za-z_.]+\(""", RegexOptions.Singleline)]
    private static partial Regex ImageSourceThroughFunction();

    [GeneratedRegex("""<Image\b[^>]*\bSource="\{x:Bind\s+[^"]*Converter=\{StaticResource ImageSource\}""", RegexOptions.Singleline)]
    private static partial Regex ImageSourceThroughConverter();

    private static IEnumerable<string> XamlFiles() =>
        Directory.GetFiles(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App"), "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

    [Fact]
    public void Image_sources_are_never_bound_through_an_xbind_function()
    {
        var offenders = XamlFiles().Where(f => ImageSourceThroughFunction().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).ToArray();

        Assert.Empty(offenders);
        // The six images that show view-model pictures use the converter (which is also called for null).
        Assert.Equal(6, XamlFiles().Sum(f => ImageSourceThroughConverter().Count(File.ReadAllText(f))));
    }
}
