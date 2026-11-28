using System.Xml.Linq;

namespace ArchiveX.Integration.Tests.Release;

/// <summary>Validates src/ArchiveX.App/Package.appxmanifest against the Phase 7 packaging policy (docs/PACKAGING.md).</summary>
public sealed class PackageManifestTests
{
    private static readonly XNamespace M = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
    private static readonly XNamespace Uap = "http://schemas.microsoft.com/appx/manifest/uap/windows10";
    private static readonly XNamespace Desktop6 = "http://schemas.microsoft.com/appx/manifest/desktop/windows10/6";
    private static readonly string AppDir = Path.Combine(RepositoryLayout.Root, "src", "ArchiveX.App");
    private static readonly XDocument Manifest = XDocument.Load(Path.Combine(AppDir, "Package.appxmanifest"));

    private static XElement Identity => Manifest.Root!.Element(M + "Identity")!;

    private static XElement Application => Manifest.Root!.Element(M + "Applications")!.Elements(M + "Application").Single();

    [Fact]
    public void Identity_is_ArchiveX_x64_with_a_numeric_version()
    {
        Assert.Equal("ArchiveX", (string?)Identity.Attribute("Name"));
        Assert.Equal("x64", (string?)Identity.Attribute("ProcessorArchitecture"));
        Assert.Matches(@"^\d{1,5}\.\d{1,5}\.\d{1,5}\.\d{1,5}$", (string?)Identity.Attribute("Version"));
        Assert.All(((string)Identity.Attribute("Version")!).Split('.'), p => Assert.InRange(int.Parse(p, System.Globalization.CultureInfo.InvariantCulture), 0, 65535));
    }

    [Fact]
    public void Display_names_are_ArchiveX()
    {
        Assert.Equal("ArchiveX", Manifest.Root!.Element(M + "Properties")!.Element(M + "DisplayName")!.Value);
        Assert.Equal("ArchiveX", (string?)Application.Element(Uap + "VisualElements")!.Attribute("DisplayName"));
    }

    [Fact]
    public void Executable_is_registered_as_a_full_trust_desktop_app_with_a_start_menu_entry()
    {
        Assert.Equal("ArchiveX.exe", (string?)Application.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)Application.Attribute("EntryPoint"));
        var visual = Application.Element(Uap + "VisualElements")!;
        Assert.NotEqual("none", (string?)visual.Attribute("AppListEntry"));
    }

    [Fact]
    public void Only_least_privilege_capabilities_are_declared()
    {
        var capabilities = Manifest.Root!.Element(M + "Capabilities")!.Elements().Select(e => (string)e.Attribute("Name")!).Order(StringComparer.Ordinal);

        Assert.Equal(["runFullTrust", "unvirtualizedResources"], capabilities);
    }

    [Fact]
    public void File_system_write_virtualization_is_disabled_so_uninstall_cannot_delete_user_data()
    {
        Assert.Equal("disabled", Manifest.Root!.Element(M + "Properties")!.Element(Desktop6 + "FileSystemWriteVirtualization")?.Value);
    }

    [Fact]
    public void Application_declares_no_extensions()
    {
        // Unsigned/dev packages refuse execution aliases (0x80073D2B); any new extension needs a policy review.
        Assert.Null(Application.Element(M + "Extensions"));
    }

    [Fact]
    public void Targets_windows_desktop_2004_or_later_matching_the_project()
    {
        var family = Manifest.Root!.Element(M + "Dependencies")!.Element(M + "TargetDeviceFamily")!;
        Assert.Equal("Windows.Desktop", (string?)family.Attribute("Name"));
        Assert.Equal("10.0.19041.0", (string?)family.Attribute("MinVersion"));

        var project = XDocument.Load(Path.Combine(AppDir, "ArchiveX.App.csproj"));
        Assert.Equal("10.0.19041.0", project.Descendants("TargetPlatformMinVersion").Single().Value);
    }

    [Fact]
    public void Every_referenced_logo_exists_in_the_required_scales()
    {
        var visual = Application.Element(Uap + "VisualElements")!;
        var logos = new[]
        {
            (string)Manifest.Root!.Element(M + "Properties")!.Element(M + "Logo")!,
            (string)visual.Attribute("Square150x150Logo")!,
            (string)visual.Attribute("Square44x44Logo")!,
            (string)visual.Element(Uap + "DefaultTile")!.Attribute("Wide310x150Logo")!,
            (string)visual.Element(Uap + "SplashScreen")!.Attribute("Image")!,
        };

        foreach (var logo in logos)
        {
            var name = Path.GetFileNameWithoutExtension(logo);
            foreach (var scale in new[] { 100, 125, 150, 200, 400 })
            {
                Assert.True(File.Exists(Path.Combine(AppDir, "Assets", $"{name}.scale-{scale}.png")), $"{name}.scale-{scale}.png missing");
            }
        }

        foreach (var size in new[] { 16, 24, 32, 48, 256 })
        {
            Assert.True(File.Exists(Path.Combine(AppDir, "Assets", $"Square44x44Logo.targetsize-{size}_altform-unplated.png")));
        }

        Assert.True(File.Exists(Path.Combine(AppDir, "Assets", "ArchiveX.ico")));
    }

    [Fact]
    public void Tile_colours_use_the_teal_accent()
    {
        var visual = Application.Element(Uap + "VisualElements")!;
        Assert.Equal("#0E8C96", (string?)visual.Attribute("BackgroundColor"));
        Assert.Contains("#0E8C96", File.ReadAllText(Path.Combine(AppDir, "Styles", "Tokens.xaml")), StringComparison.Ordinal); // V1 UI Redesign: accent ramp lives in the tokens
    }

    [Fact]
    public void Declared_languages_have_resource_folders()
    {
        var languages = Manifest.Root!.Element(M + "Resources")!.Elements(M + "Resource").Select(r => (string)r.Attribute("Language")!);

        Assert.All(languages, l => Assert.True(Directory.Exists(Path.Combine(AppDir, "Strings", l)), l));
    }

    [Fact]
    public void Default_publisher_is_the_development_identity_and_matches_the_project()
    {
        var project = XDocument.Load(Path.Combine(AppDir, "ArchiveX.App.csproj"));
        var projectPublisher = project.Descendants("ArchiveXPackagePublisher").Single().Value;

        Assert.Equal("CN=ArchiveX Development", (string?)Identity.Attribute("Publisher"));
        Assert.Equal((string?)Identity.Attribute("Publisher"), projectPublisher);
    }

    [Fact]
    public void Package_family_name_algorithm_matches_windows()
    {
        // Known Windows value for Microsoft's publisher (e.g. Microsoft.WindowsCalculator_8wekyb3d8bbwe).
        Assert.Equal("8wekyb3d8bbwe", PackageIdentity.PublisherId("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US"));
        Assert.Equal("ArchiveX_b9jdka5tj480g", PackageIdentity.FamilyName("ArchiveX", "CN=ArchiveX Development"));
    }
}
