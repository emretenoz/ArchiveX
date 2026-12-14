using System.Text.Json.Nodes;
using ArchiveX.Application.Plugins;

namespace ArchiveX.Plugins.Tests;

/// <summary>Check #2 audit probe: an exporter plugin must not be able to choose an executable file type for its output.</summary>
public sealed class Check2AuditTests
{
    private const string Exporter = """
        {
          "manifestVersion": 1,
          "id": "example.exporter",
          "name": "Exporter",
          "description": "Exports.",
          "version": "1.0.0",
          "publisher": "Example",
          "contract": "1.0",
          "entryPoint": { "assembly": "Good.Plugin.dll", "type": "Good.Plugin.Entry" },
          "extensions": [ { "type": "metadataExporter", "fileExtension": "csv", "formatName": "CSV spreadsheet" } ],
          "permissions": { "required": [ "catalog.items.read", "export.write" ], "optional": [] }
        }
        """;

    [Fact]
    public void Control_the_csv_exporter_manifest_is_valid()
    {
        var result = PluginManifestParser.Parse(Exporter);
        Assert.True(result.IsValid, string.Join(", ", result.Problems));
    }

    [Theory]
    [InlineData("cmd")]
    [InlineData("bat")]
    [InlineData("hta")]
    [InlineData("ps1")]
    [InlineData("vbs")]
    [InlineData("js")]
    [InlineData("lnk")]
    [InlineData("url")]
    [InlineData("reg")]
    [InlineData("msi")]
    [InlineData("scr")]
    [InlineData("exe")]
    public void An_exporter_cannot_declare_an_executable_file_extension(string extension)
    {
        var node = JsonNode.Parse(Exporter)!.AsObject();
        node["extensions"]![0]!["fileExtension"] = extension;
        var result = PluginManifestParser.Parse(node.ToJsonString());
        TestContext.Current.TestOutputHelper?.WriteLine(extension + ": valid=" + result.IsValid + " " + string.Join(", ", result.Problems));
        Assert.False(result.IsValid, $"A manifest whose exporter writes '.{extension}' files labelled 'CSV spreadsheet' was accepted.");
    }
}
