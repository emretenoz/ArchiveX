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
    [InlineData("xml")] // final re-audit RA-07: XML opens in browsers and Office, which can run active content (XSLT, external entities)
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

    // Check #2 final re-audit (RA-07): the destination check was a bare StartsWith on the plugin folder; ArchiveX's own data folder
    // (database, backups) and the managed vault were not excluded.
    [Theory]
    [InlineData("data")]
    [InlineData("vault")]
    [InlineData("plugins")]
    public async Task The_export_service_refuses_a_destination_inside_ArchiveX_data_or_the_vault(string where)
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(1, "a");
        await lab.InstallAsync(PluginLab.ExporterPackage);
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var ct = TestContext.Current.CancellationToken;
        var root = where switch
        {
            "data" => lab.Library.Get<ArchiveX.Application.Abstractions.IAppPaths>().Root,
            "vault" => await lab.Library.Get<ArchiveX.Application.Storage.IManagedStorageLocation>().GetRootAsync(ct),
            _ => lab.Library.Get<PluginService>().Layout.Root,
        };
        Directory.CreateDirectory(Path.Combine(root, "alt"));
        var destination = Path.Combine(root, "alt", "export.csv");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            lab.Library.Get<PluginExportService>().ExportAsync(PluginLab.ExporterId, PluginItemScope.All, destination, null, ct));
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
    /// <summary>
    /// CHECK2-009: a call waiting for a host slot when the plugin is disabled must not start the plugin afterwards with the old grants.
    /// Both host slots are held by two other plugins; the third call waits; the plugin is disabled; a slot frees up.
    /// </summary>
    [Fact]
    public async Task A_plugin_disabled_while_its_call_waits_for_a_host_is_refused_when_the_slot_frees()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.InstallAndEnableClassifierAsync();
        await lab.InstallFaultAsync("ok");
        await lab.InstallAsync(PluginLab.ExporterPackage);
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(2, PluginService.MaxConcurrentHosts);

        var first = await lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier,
            [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], ct);
        var second = await lab.Plugins.OpenSessionAsync(PluginLab.FaultId, PluginExtensionTypes.MetadataClassifier,
            [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], ct);
        var waiting = lab.Plugins.OpenSessionAsync(PluginLab.ExporterId, PluginExtensionTypes.MetadataExporter,
            [PluginPermissions.ReadItems, PluginPermissions.WriteExport], ct);
        await Task.Delay(200, ct);
        Assert.False(waiting.IsCompleted, "the third call should wait for a host slot");

        await lab.Plugins.DisableAsync(PluginLab.ExporterId, ct);
        await first.DisposeAsync();

        var refused = await Assert.ThrowsAsync<PluginPermissionException>(() => waiting);
        Assert.Equal(PluginLab.ExporterId, refused.PluginId);
        await second.DisposeAsync();

        // The refused call gave its slot back: an enabled plugin still gets a host.
        await using var again = await lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier,
            [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], ct);
    }
    /// <summary>CHECK2-010: an update naming another publisher inherits no grants, starts disabled, and the preview says so.</summary>
    [Fact]
    public async Task An_update_from_another_publisher_inherits_nothing_and_is_shown_as_such()
    {
        var ct = TestContext.Current.CancellationToken;
        using var lab = await PluginLab.CreateAsync();
        await lab.InstallAndEnableClassifierAsync();
        static string Version(string m, string v) => m.Replace("\"version\": \"1.0.0\"", $"\"version\": \"{v}\"", StringComparison.Ordinal);

        // Same publisher: grants and enablement carry over (behaviour kept).
        var same = await lab.Plugins.PreviewPackageAsync(lab.Repack(PluginLab.ClassifierPackage, m => Version(m, "1.1.0")), ct);
        Assert.False(same.PublisherChanged);
        var kept = await lab.Plugins.InstallAsync(same.Token, ct);
        Assert.True(kept.Enabled);
        Assert.NotEmpty(kept.Granted);

        // Another publisher, same id: the preview names both publishers and the update inherits nothing.
        var other = await lab.Plugins.PreviewPackageAsync(lab.Repack(PluginLab.ClassifierPackage, m => Version(m, "1.2.0")
            .Replace("\"publisher\": \"ArchiveX SDK samples\"", "\"publisher\": \"Someone Else\"", StringComparison.Ordinal)), ct);
        Assert.True(other.CanInstall, string.Join(",", other.ManifestProblems));
        Assert.True(other.PublisherChanged);
        Assert.Equal("ArchiveX SDK samples", other.InstalledPublisher);
        var replaced = await lab.Plugins.InstallAsync(other.Token, ct);
        Assert.False(replaced.Enabled);
        Assert.True(replaced.NeedsApproval);
        Assert.Empty(replaced.Granted);
        await Assert.ThrowsAsync<PluginPermissionException>(() => lab.Plugins.OpenSessionAsync(PluginLab.ClassifierId, PluginExtensionTypes.MetadataClassifier,
            [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], ct));
    }
    /// <summary>CHECK2-028: plugin ids name folders, so Windows device names are refused.</summary>
    [Theory]
    [InlineData("nul")]
    [InlineData("con.tools")]
    [InlineData("com1.plugin")]
    [InlineData("lpt9")]
    [InlineData("aux.x")]
    public void A_reserved_device_name_is_not_a_plugin_id(string id)
    {
        var node = JsonNode.Parse(Exporter)!.AsObject();
        node["id"] = id;
        var result = PluginManifestParser.Parse(node.ToJsonString());
        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Error == ManifestError.InvalidId);
    }
}
