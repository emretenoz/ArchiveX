using System.Text.Json.Nodes;
using ArchiveX.Application.Plugins;
using ArchiveX.Application.Security;
using ArchiveX.Plugin;

namespace ArchiveX.Plugins.Tests;

/// <summary>
/// CHECK2-002 regression tests (from docs/audits/check2-probes/Plugins.Check2AuditTests.cs): an exporter plugin cannot produce a file
/// with an executable type, the export service refuses such a destination itself, and plugin output carries Mark-of-the-Web.
/// </summary>
public sealed class Check2RegressionTests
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

    private static string WithExtension(string extension)
    {
        var node = JsonNode.Parse(Exporter)!.AsObject();
        node["extensions"]![0]!["fileExtension"] = extension;
        return node.ToJsonString();
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    [InlineData("txt")]
    [InlineData("xml")]
    public void A_data_exporter_manifest_is_valid(string extension)
    {
        var result = PluginManifestParser.Parse(WithExtension(extension));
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
    [InlineData("html")]
    [InlineData("svg")]
    [InlineData("wsf")]
    [InlineData("jar")]
    public void An_exporter_cannot_declare_an_executable_or_scriptable_file_extension(string extension)
    {
        var result = PluginManifestParser.Parse(WithExtension(extension));
        Assert.False(result.IsValid, $"A manifest whose exporter writes '.{extension}' files labelled 'CSV spreadsheet' was accepted.");
    }

    [Theory]
    [InlineData("export.cmd")]
    [InlineData("export.csv.exe")]
    [InlineData("export")]
    [InlineData("export.CMD")]
    public async Task The_export_service_refuses_a_non_data_destination_even_for_a_valid_plugin(string name)
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1, "a");
        await lab.InstallAsync(PluginLab.ExporterPackage);
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var destination = lab.Directory.Combine(name);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            lab.Library.Get<PluginExportService>().ExportAsync(PluginLab.ExporterId, PluginItemScope.All, destination, null, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task Exported_file_carries_mark_of_the_web()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(2, "a");
        await lab.InstallAsync(PluginLab.ExporterPackage);
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var destination = lab.Directory.Combine("export.csv");
        await lab.Library.Get<PluginExportService>().ExportAsync(PluginLab.ExporterId, PluginItemScope.All, destination, null, TestContext.Current.CancellationToken);
        Assert.Equal(ZoneIdentifier.Internet, ZoneIdentifier.Read(destination));
    }
}
