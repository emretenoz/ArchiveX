using System.Text;
using System.Text.Json.Nodes;
using ArchiveX.Application.Plugins;
using ArchiveX.Plugin;

namespace ArchiveX.Plugins.Tests;

/// <summary>Contract and manifest tests: strict parsing, every refusal, version ordering and contract compatibility.</summary>
public sealed class ManifestTests
{
    private const string Valid = """
        {
          "manifestVersion": 1,
          "id": "example.good-plugin",
          "name": "Good plugin",
          "description": "Does good things.",
          "version": "2.1.0",
          "publisher": "Example",
          "contract": "1.0",
          "entryPoint": { "assembly": "Good.Plugin.dll", "type": "Good.Plugin.Entry" },
          "extensions": [ { "type": "metadataClassifier" } ],
          "permissions": { "required": [ "catalog.items.read", "labels.write" ], "optional": [ "catalog.tags.read" ] }
        }
        """;

    private static ManifestParseResult With(Action<JsonObject> change)
    {
        var node = JsonNode.Parse(Valid)!.AsObject();
        change(node);
        return PluginManifestParser.Parse(node.ToJsonString());
    }

    private static void Refused(ManifestParseResult result, ManifestError error)
    {
        Assert.False(result.IsValid);
        Assert.Null(result.Manifest);
        Assert.Contains(result.Problems, p => p.Error == error);
    }

    [Fact]
    public void A_valid_manifest_parses_with_every_field()
    {
        var result = PluginManifestParser.Parse(Valid);
        Assert.True(result.IsValid, string.Join(", ", result.Problems));
        var m = result.Manifest!;
        Assert.Equal("example.good-plugin", m.Id);
        Assert.Equal(new PluginVersion(2, 1, 0, null), m.Version);
        Assert.Equal(new ContractRequirement(1, 0), m.Contract);
        Assert.Equal("Good.Plugin.dll", m.EntryAssembly);
        Assert.True(m.Implements(PluginExtensionTypes.MetadataClassifier));
        Assert.False(m.Implements(PluginExtensionTypes.MetadataExporter));
        Assert.Equal([PluginPermissions.ReadItems, PluginPermissions.WriteLabels], m.RequiredPermissions);
        Assert.Equal([PluginPermissions.ReadTags], m.OptionalPermissions);
    }

    [Theory]
    [InlineData(@"samples\ArchiveX.Sample.MetadataClassifier\archivex-plugin.json")]
    [InlineData(@"samples\ArchiveX.Sample.MetadataExporter\archivex-plugin.json")]
    [InlineData(@"tests\Helpers\ArchiveX.Plugin.FaultSample\archivex-plugin.json")]
    public void The_shipped_example_manifests_are_valid(string relative)
    {
        var path = Path.Combine(RepositoryRoot(), relative);
        var result = PluginManifestParser.Parse(File.ReadAllBytes(path));
        Assert.True(result.IsValid, string.Join(", ", result.Problems));
    }

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ArchiveX.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    [Theory]
    [InlineData("id")]
    [InlineData("name")]
    [InlineData("version")]
    [InlineData("publisher")]
    [InlineData("contract")]
    [InlineData("entryPoint")]
    [InlineData("extensions")]
    [InlineData("permissions")]
    public void A_missing_required_field_is_refused(string field) => Refused(With(o => o.Remove(field)), ManifestError.MissingField);

    [Fact]
    public void Unknown_fields_are_refused_also_nested()
    {
        Refused(With(o => o["settings"] = new JsonObject()), ManifestError.UnknownField);
        Refused(With(o => o["entryPoint"]!["path"] = "C:\\x.dll"), ManifestError.UnknownField);
    }

    [Fact]
    public void Duplicate_fields_are_refused()
    {
        var json = Valid.Replace("\"name\": \"Good plugin\",", "\"name\": \"Good plugin\", \"name\": \"Evil twin\",", StringComparison.Ordinal);
        Refused(PluginManifestParser.Parse(json), ManifestError.DuplicateField);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(99)]
    public void Other_manifest_versions_are_refused_without_reading_further(int version)
    {
        var result = With(o => o["manifestVersion"] = version);
        Refused(result, ManifestError.UnsupportedManifestVersion);
        Assert.Single(result.Problems);
    }

    [Theory]
    [InlineData("Upper.Case")]
    [InlineData("a")]
    [InlineData("has space")]
    [InlineData("..")]
    [InlineData("a..b")]
    [InlineData("-lead")]
    [InlineData("x/y")]
    [InlineData("x\\y")]
    public void Invalid_ids_are_refused(string id) =>
        Assert.Contains(With(o => o["id"] = id).Problems, p => p.Error is ManifestError.InvalidId or ManifestError.InvalidText);

    [Theory]
    [InlineData("archivex.official")]
    [InlineData("archivex-core")]
    public void Ids_that_look_first_party_are_refused(string id) => Refused(With(o => o["id"] = id), ManifestError.ReservedId);

    [Theory]
    [InlineData("1.0")]
    [InlineData("01.0.0")]
    [InlineData("1.0.0+build")]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0-")]
    public void Invalid_versions_are_refused(string version) =>
        Assert.Contains(With(o => o["version"] = version).Problems, p => p.Error is ManifestError.InvalidVersion or ManifestError.InvalidText);

    [Theory]
    [InlineData("1")]
    [InlineData("1.0.0")]
    [InlineData("0.9")]
    [InlineData(">=1.0")]
    [InlineData("1.x")]
    public void Invalid_contract_ranges_are_refused(string contract) =>
        Assert.Contains(With(o => o["contract"] = contract).Problems, p => p.Error is ManifestError.InvalidContract or ManifestError.InvalidText);

    [Theory]
    [InlineData("..\\Evil.dll")]
    [InlineData("../Evil.dll")]
    [InlineData("C:\\Windows\\System32\\x.dll")]
    [InlineData("sub/Plugin.dll")]
    [InlineData("Plugin.exe")]
    [InlineData("\\\\server\\share\\x.dll")]
    [InlineData("Plugin.dll:stream")]
    public void Entry_assemblies_must_be_a_plain_dll_name(string assembly) =>
        Refused(With(o => o["entryPoint"]!["assembly"] = assembly), ManifestError.InvalidEntryPoint);

    [Theory]
    [InlineData("System.Diagnostics.Process, System")]
    [InlineData("Type[]")]
    [InlineData("1Type")]
    public void Entry_types_must_be_a_plain_type_name(string type) => Refused(With(o => o["entryPoint"]!["type"] = type), ManifestError.InvalidEntryPoint);

    [Fact]
    public void Unknown_extension_types_and_duplicates_are_refused()
    {
        Refused(With(o => o["extensions"] = JsonNode.Parse("[{\"type\":\"shellCommand\"}]")), ManifestError.InvalidExtension);
        Refused(With(o => o["extensions"] = JsonNode.Parse("[{\"type\":\"metadataClassifier\"},{\"type\":\"metadataClassifier\"}]")), ManifestError.DuplicateExtension);
        Refused(With(o => o["extensions"] = new JsonArray()), ManifestError.InvalidExtension);
    }

    [Fact]
    public void Exporters_need_a_safe_file_extension()
    {
        Refused(With(o =>
        {
            o["extensions"] = JsonNode.Parse("[{\"type\":\"metadataExporter\",\"fileExtension\":\"exe/../x\",\"formatName\":\"X\"}]");
            o["permissions"] = JsonNode.Parse("{\"required\":[\"catalog.items.read\",\"export.write\"]}");
        }), ManifestError.InvalidExtension);
    }

    [Theory]
    [InlineData("files.read")]
    [InlineData("network")]
    [InlineData("FullAccess")]
    [InlineData("catalog.items.write")]
    public void Unknown_permissions_are_refused_required_or_optional(string permission)
    {
        Refused(With(o => o["permissions"]!["required"]!.AsArray().Add(permission)), ManifestError.UnknownPermission);
        Refused(With(o => o["permissions"]!["optional"] = new JsonArray(permission)), ManifestError.UnknownPermission);
    }

    [Fact]
    public void A_permission_listed_twice_is_refused() =>
        Refused(With(o => o["permissions"]!["optional"] = new JsonArray(PluginPermissions.ReadItems)), ManifestError.DuplicatePermission);

    [Fact]
    public void An_extension_needs_its_permissions_as_required() =>
        Refused(With(o => o["permissions"] = JsonNode.Parse("{\"required\":[\"catalog.items.read\"],\"optional\":[\"labels.write\"]}")), ManifestError.MissingRequiredPermission);

    [Theory]
    [InlineData("Evil\u202Egnp.exe")]
    [InlineData("Line\nbreak")]
    [InlineData(" padded")]
    public void Display_text_with_control_or_direction_characters_is_refused(string name) => Refused(With(o => o["name"] = name), ManifestError.InvalidText);

    [Fact]
    public void Oversized_manifests_are_refused_before_parsing()
    {
        var json = Valid.Replace("Does good things.", new string('a', PluginManifestParser.MaxBytes), StringComparison.Ordinal);
        Refused(PluginManifestParser.Parse(json), ManifestError.TooLarge);
    }

    [Fact]
    public void Deeply_nested_content_is_refused()
    {
        var deep = new StringBuilder("{\"manifestVersion\":1,\"x\":");
        for (var i = 0; i < 20; i++)
        {
            deep.Append("{\"a\":");
        }

        deep.Append('1').Append('}', 21);
        Refused(PluginManifestParser.Parse(deep.ToString()), ManifestError.TooDeep);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"manifestVersion\":1,} ")]
    [InlineData("// comment\n{}")]
    public void Non_object_or_malformed_json_is_refused(string json) => Assert.False(PluginManifestParser.Parse(json).IsValid);

    [Fact]
    public void Wrong_value_types_are_refused()
    {
        Refused(With(o => o["name"] = 5), ManifestError.WrongType);
        Refused(With(o => o["manifestVersion"] = "1"), ManifestError.WrongType);
        Refused(With(o => o["permissions"]!["required"] = "catalog.items.read"), ManifestError.WrongType);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("1.2.0", "1.10.0", -1)]
    [InlineData("2.0.0", "1.99.99", 1)]
    [InlineData("1.0.0-beta", "1.0.0", -1)]
    [InlineData("1.0.0-alpha", "1.0.0-beta", -1)]
    [InlineData("1.0.0-alpha.2", "1.0.0-alpha.10", -1)]
    [InlineData("1.0.0-rc.1", "1.0.0-rc.1", 0)]
    public void Versions_order_like_semver(string a, string b, int sign)
    {
        Assert.Equal(sign, Math.Sign(PluginVersion.TryParse(a)!.CompareTo(PluginVersion.TryParse(b))));
        Assert.Equal(-sign, Math.Sign(PluginVersion.TryParse(b)!.CompareTo(PluginVersion.TryParse(a))));
    }

    [Theory]
    [InlineData(1, 0, 1, 0, CompatibilityState.Compatible)]
    [InlineData(1, 0, 1, 3, CompatibilityState.Compatible)]
    [InlineData(1, 4, 1, 3, CompatibilityState.NeedsNewerArchiveX)]
    [InlineData(2, 0, 1, 9, CompatibilityState.WrongMajor)]
    [InlineData(1, 0, 2, 0, CompatibilityState.WrongMajor)]
    public void Contract_compatibility_follows_major_and_minor(int major, int minor, int hostMajor, int hostMinor, CompatibilityState expected) =>
        Assert.Equal(expected, PluginCompatibility.Check(new ContractRequirement(major, minor), hostMajor, hostMinor).State);

    [Fact]
    public void This_host_implements_contract_1_0() => Assert.Equal("1.0", PluginContract.Version);
}
