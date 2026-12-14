using System.Text.RegularExpressions;
using System.Xml.Linq;
using ArchiveX.Application.Versioning;

namespace ArchiveX.Integration.Tests.Release;

/// <summary>Keeps the central version policy, the package manifest, docs, CI and repository hygiene consistent.</summary>
public sealed partial class ReleaseConfigurationTests
{
    private static readonly string Root = RepositoryLayout.Root;
    private static readonly XDocument Props = XDocument.Load(Path.Combine(Root, "Directory.Build.props"));

    private static string Property(string name) => Props.Descendants(name).First().Value.Trim();

    private static AppVersion PlannedVersion =>
        AppVersion.Parse(Property("ArchiveXVersionPrefix") + (Property("ArchiveXVersionSuffix") is { Length: > 0 } s ? "-" + s : string.Empty));

    [Fact]
    public void Planned_release_is_1_0_0()
    {
        Assert.Equal("1.0.0", PlannedVersion.ToDisplayString()); // v1.0 release (ADR-170); was 0.2.0-preview (CHECK2-018)
        Assert.False(PlannedVersion.IsPreRelease);
        Assert.Equal("0", Property("ArchiveXPackageRevision"));
    }

    [Fact]
    public void Assembly_file_and_package_versions_derive_from_one_place()
    {
        Assert.Equal("$(ArchiveXVersionPrefix).0", Property("AssemblyVersion"));
        Assert.Equal("$(ArchiveXVersionPrefix).$(ArchiveXPackageRevision)", Property("FileVersion"));
        Assert.Equal("$(ArchiveXVersionPrefix).$(ArchiveXPackageRevision)", Property("ArchiveXPackageVersion"));
        Assert.Equal("$(ArchiveXVersionPrefix)", Property("VersionPrefix"));
        Assert.Equal("$(ArchiveXVersionSuffix)", Property("VersionSuffix"));

        // No project may set its own version — except the public plugin SDK, which is versioned by its contract (ADR-128): its
        // AssemblyVersion must follow the contract major, never the ArchiveX version, or every plugin would break with each release.
        foreach (var project in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            if (Path.GetFileNameWithoutExtension(project) == "ArchiveX.Plugin.Abstractions")
            {
                var sdk = XDocument.Load(project);
                Assert.Equal($"{ArchiveX.Plugin.PluginContract.Major}.0.0.0", sdk.Descendants("AssemblyVersion").Single().Value);
                continue;
            }

            var doc = XDocument.Load(project);
            Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName is "Version" or "AssemblyVersion" or "FileVersion" or "VersionPrefix");
        }
    }

    [Fact]
    public void Manifest_default_version_matches_the_central_policy()
    {
        var manifest = XDocument.Load(Path.Combine(Root, "src", "ArchiveX.App", "Package.appxmanifest"));
        var identity = manifest.Root!.Element(XName.Get("Identity", "http://schemas.microsoft.com/appx/manifest/foundation/windows10"))!;

        var expected = PlannedVersion.ToPackageVersion(int.Parse(Property("ArchiveXPackageRevision"), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(expected.ToString(), (string?)identity.Attribute("Version"));
    }

    [Fact]
    public void Built_assemblies_carry_the_policy_version()
    {
        var assembly = typeof(AppVersion).Assembly;
        var informational = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;

        Assert.Equal(PlannedVersion, AppVersion.Parse(informational));
        Assert.Equal(new Version(PlannedVersion.Major, PlannedVersion.Minor, PlannedVersion.Patch, 0), assembly.GetName().Version);
    }

    [Fact]
    public void Release_notes_exist_for_the_planned_version()
    {
        var notes = Path.Combine(Root, "docs", "release-notes", PlannedVersion.ToDisplayString() + ".md");
        Assert.True(File.Exists(notes), notes);
        Assert.Contains(PlannedVersion.ToDisplayString(), File.ReadAllText(notes), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("RELEASE.md")]
    [InlineData("PACKAGING.md")]
    [InlineData("INSTALLATION.md")]
    [InlineData("RELEASE_CHECKLIST.md")]
    public void Release_documentation_exists_and_names_the_version(string file)
    {
        var path = Path.Combine(Root, "docs", file);
        Assert.True(File.Exists(path), path);
        Assert.Contains(PlannedVersion.ToDisplayString(), File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Development_builds_stay_unpackaged_and_msix_is_opt_in()
    {
        var project = XDocument.Load(Path.Combine(Root, "src", "ArchiveX.App", "ArchiveX.App.csproj"));
        var types = project.Descendants("WindowsPackageType").ToDictionary(e => (string)e.Attribute("Condition")!, e => e.Value);

        Assert.Equal("None", types["'$(ArchiveXPackage)' != 'true'"]);
        Assert.Equal("MSIX", types["'$(ArchiveXPackage)' == 'true'"]);
        Assert.Equal("false", project.Descendants("AppxPackageSigningEnabled").Single().Value);
    }

    [Fact]
    public void Repository_contains_no_signing_material_or_runtime_data()
    {
        var forbidden = new[] { ".pfx", ".p12", ".pvk", ".snk", ".cer", ".db", ".db-wal", ".db-shm", ".msix", ".msixbundle", ".appx" };
        var skip = new[] { $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
            $"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", $"{Path.DirectorySeparatorChar}artifacts{Path.DirectorySeparatorChar}",
            $"{Path.DirectorySeparatorChar}TestResults{Path.DirectorySeparatorChar}" };
        var found = Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Where(f => !skip.Any(s => f.Contains(s, StringComparison.OrdinalIgnoreCase)))
            .Where(f => forbidden.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase));
        Assert.Empty(found);

        var ignore = File.ReadAllText(Path.Combine(Root, ".gitignore"));
        foreach (var pattern in new[] { "artifacts/", "*.pfx", "*.p12", "*.pvk", "*.cer", "*.msix", "*.db" })
        {
            Assert.Contains(pattern, ignore, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Release_scripts_embed_no_credentials()
    {
        foreach (var script in Directory.EnumerateFiles(PowerShellRunner.ScriptsRoot, "*.ps*1"))
        {
            var text = File.ReadAllText(script);
            Assert.DoesNotMatch(CredentialAssignment(), text);
            Assert.DoesNotContain("ConvertTo-SecureString", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("-AllowUnsigned", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Ci_workflow_is_least_privilege_and_never_publishes()
    {
        var workflow = File.ReadAllText(Path.Combine(Root, ".github", "workflows", "build.yml"));

        Assert.Matches(@"(?m)^permissions:\s*\r?\n\s+contents:\s*read\s*$", workflow);
        Assert.DoesNotContain("contents: write", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets.", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("action-gh-release", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request_target", workflow, StringComparison.Ordinal);
        Assert.Contains("runs-on: windows-", workflow, StringComparison.Ordinal);
        Assert.Contains("persist-credentials: false", workflow, StringComparison.Ordinal);
        Assert.Contains("Build-ArchiveXRelease.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("Test-ArchiveXReleaseArtifacts.ps1", workflow, StringComparison.Ordinal);
        Assert.Contains("actions/upload-artifact", workflow, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"(?i)(password|secret|token|apikey)\s*=\s*['""][^'""$]{4,}['""]")]
    private static partial Regex CredentialAssignment();
}
