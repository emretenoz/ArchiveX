using System.Xml.Linq;

namespace ArchiveX.Integration.Tests;

/// <summary>Enforces the layer dependency rules documented in docs/ARCHITECTURE.md.</summary>
public class ArchitectureTests
{
    private static readonly Dictionary<string, string[]> AllowedReferences = new(StringComparer.Ordinal)
    {
        ["ArchiveX.Domain"] = [],
        // Phase 17: the public plugin SDK has no dependencies; Application uses its contract types and permission names.
        ["ArchiveX.Plugin.Abstractions"] = [],
        ["ArchiveX.Application"] = ["ArchiveX.Domain", "ArchiveX.Plugin.Abstractions"],
        ["ArchiveX.Infrastructure"] = ["ArchiveX.Domain", "ArchiveX.Application"],
        ["ArchiveX.Storage"] = ["ArchiveX.Domain", "ArchiveX.Application"],
        ["ArchiveX.Indexing"] = ["ArchiveX.Domain", "ArchiveX.Application"],
        ["ArchiveX.Preview"] = ["ArchiveX.Domain", "ArchiveX.Application"],
        // Phase 13.1 decoder worker: only the preview engine (it never sees the database, storage, indexing or UI).
        ["ArchiveX.MediaWorker"] = ["ArchiveX.Domain", "ArchiveX.Application", "ArchiveX.Preview"],
        // Phase 17 plugin host (ADR-130): only the SDK. Not the media worker, no catalog, storage, settings or UI.
        ["ArchiveX.PluginHost"] = ["ArchiveX.Plugin.Abstractions"],
        // Phase 11 (ADR-081): view models; no Infrastructure (they use Application contracts) and no WinUI package.
        ["ArchiveX.Presentation"] = ["ArchiveX.Domain", "ArchiveX.Application", "ArchiveX.Storage", "ArchiveX.Indexing", "ArchiveX.Preview"],
        ["ArchiveX.App"] =
        [
            "ArchiveX.Domain", "ArchiveX.Application", "ArchiveX.Infrastructure",
            "ArchiveX.Storage", "ArchiveX.Indexing", "ArchiveX.Preview", "ArchiveX.Presentation", "ArchiveX.MediaWorker",
            "ArchiveX.PluginHost",
        ],
    };

    public static TheoryData<string> SourceProjects() => new(AllowedReferences.Keys);

    [Theory]
    [MemberData(nameof(SourceProjects))]
    public void Project_references_only_allowed_layers(string project)
    {
        var references = ProjectReferences(Path.Combine(RepositoryLayout.Root, "src", project, project + ".csproj"));

        var forbidden = references.Except(AllowedReferences[project], StringComparer.Ordinal).ToArray();
        Assert.True(forbidden.Length == 0, $"{project} has forbidden references: {string.Join(", ", forbidden)}");
    }

    [Fact]
    public void Every_source_project_is_covered_by_the_rules()
    {
        var onDisk = Directory.GetDirectories(Path.Combine(RepositoryLayout.Root, "src"))
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal);

        Assert.Equal(AllowedReferences.Keys.Order(StringComparer.Ordinal), onDisk);
    }

    [Fact]
    public void Sdk_and_plugin_host_have_no_packages_and_the_examples_compile_against_the_sdk_only()
    {
        foreach (var project in new[] { "ArchiveX.Plugin.Abstractions", "ArchiveX.PluginHost" })
        {
            Assert.Empty(XDocument.Load(Path.Combine(RepositoryLayout.Root, "src", project, project + ".csproj")).Descendants("PackageReference"));
        }

        foreach (var sample in Directory.GetDirectories(Path.Combine(RepositoryLayout.Root, "samples")))
        {
            var csproj = Path.Combine(sample, Path.GetFileName(sample) + ".csproj");
            Assert.Equal(["ArchiveX.Plugin.Abstractions"], ProjectReferences(csproj));
            Assert.Empty(XDocument.Load(csproj).Descendants("PackageReference"));
        }
    }

    [Fact]
    public void Presentation_has_no_UI_framework_package()
    {
        var packages = XDocument.Load(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.Presentation", "ArchiveX.Presentation.csproj"))
            .Descendants("PackageReference").Select(e => e.Attribute("Include")!.Value).ToArray();
        var useWinUi = XDocument.Load(Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.Presentation", "ArchiveX.Presentation.csproj"))
            .Descendants("UseWinUI").Any(e => string.Equals(e.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase));

        Assert.DoesNotContain(packages, p => p.StartsWith("Microsoft.WindowsAppSDK", StringComparison.Ordinal) || p.StartsWith("Microsoft.WinUI", StringComparison.Ordinal));
        Assert.False(useWinUi);
    }

    [Fact]
    public void Package_versions_are_pinned_centrally()
    {
        var offenders = Directory.GetFiles(RepositoryLayout.Root, "*.csproj", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => XDocument.Load(f).Descendants("PackageReference")
                .Where(e => e.Attribute("Version") is not null)
                .Select(e => $"{Path.GetFileName(f)}: {e.Attribute("Include")?.Value}"))
            .ToArray();

        Assert.True(offenders.Length == 0, "Versions must live in Directory.Packages.props: " + string.Join(", ", offenders));
    }

    private static string[] ProjectReferences(string csproj) =>
        XDocument.Load(csproj).Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")!.Value.Replace('\\', Path.DirectorySeparatorChar)))
            .ToArray();
}
