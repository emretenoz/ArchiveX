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
    /// <summary>
    /// Check #2 safety re-audit (round 4, 010 residual): a package installed over a plugin "removed, data kept" was given the kept data
    /// whatever publisher it named, without a word (the publisher is an unsigned string). A package naming another publisher is refused
    /// until the kept data is deleted; the same publisher still gets its data back.
    /// </summary>
    [Fact]
    public async Task A_package_from_another_publisher_is_not_given_the_kept_data_of_a_removed_plugin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var lab = await PluginLab.CreateAsync();
        await lab.InstallAndEnableClassifierAsync();
        var data = lab.Plugins.Layout.DataFolder(PluginLab.ClassifierId);
        var marker = Path.Combine(data, "notlar.txt");
        File.WriteAllText(marker, "kullanıcı verisi");
        Assert.Equal(PluginRemovalResult.RemovedDataKept, await lab.Plugins.RemoveAsync(PluginLab.ClassifierId, removeData: false, ct));

        var other = await lab.Plugins.PreviewPackageAsync(lab.Repack(PluginLab.ClassifierPackage,
            m => m.Replace("\"publisher\": \"ArchiveX SDK samples\"", "\"publisher\": \"Someone Else\"", StringComparison.Ordinal)), ct);
        Assert.Empty(other.ManifestProblems);
        Assert.False(other.CanInstall, "a package naming another publisher must not be offered the kept data");
        Assert.True(other.KeptDataPublisherChanged); // the preview says why (both publishers are shown)
        Assert.Equal("ArchiveX SDK samples", other.KeptDataPublisher);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lab.Plugins.InstallAsync(other.Token, ct));
        Assert.Equal("kullanıcı verisi", File.ReadAllText(marker));
        Assert.Equal(PluginStatus.RemovedDataKept, (await lab.Plugins.GetAsync(PluginLab.ClassifierId, ct))!.Status);

        // The same publisher gets its kept data back (behaviour kept), disabled and without grants like any new install.
        var same = await lab.Plugins.PreviewPackageAsync(lab.Repack(PluginLab.ClassifierPackage, m => m), ct);
        Assert.True(same.CanInstall);
        Assert.False(same.KeptDataPublisherChanged);
        var reinstalled = await lab.Plugins.InstallAsync(same.Token, ct);
        Assert.False(reinstalled.Enabled);
        Assert.Equal("kullanıcı verisi", File.ReadAllText(marker));
    }

    /// <summary>
    /// Check #2 safety re-audit (round 4, RA-07 residual): a host that was still starting when a removal landed was not stopped (the
    /// session had no host to end yet); the session was dropped from the broker, so the removal went on deleting the plugin's files while
    /// its code was initializing, and the host attached afterwards. The start is now cancelled, the removal waits until it has settled,
    /// and the call is refused.
    /// </summary>
    [Fact]
    public async Task A_plugin_removed_while_its_host_is_still_starting_is_stopped_and_removed_completely()
    {
        var ct = TestContext.Current.CancellationToken;
        using var lab = await PluginLab.CreateAsync(PluginLab.ShortDeadlines);
        await lab.InstallFaultAsync("ok");
        await lab.SetModeAsync("init-hang"); // the plugin's initialization does not return: the host stays "starting"
        var opening = lab.Plugins.OpenSessionAsync(PluginLab.FaultId, PluginExtensionTypes.MetadataClassifier,
            [PluginPermissions.ReadItems, PluginPermissions.WriteLabels], ct);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await lab.Plugins.GetAsync(PluginLab.FaultId, ct))!.Status != PluginStatus.Loading && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, ct);
        }

        await Task.Delay(1500, ct); // the host process runs the plugin's initialization now (its init deadline is 3 s)
        Assert.False(opening.IsCompleted, "the host should still be starting");

        var removed = await lab.Plugins.RemoveAsync(PluginLab.FaultId, removeData: true, ct);

        Assert.Equal(PluginRemovalResult.Removed, removed);
        Assert.False(Directory.Exists(lab.Layout.PluginPackagesFolder(PluginLab.FaultId)));
        await Assert.ThrowsAsync<PluginPermissionException>(() => opening);
        Assert.False(lab.Plugins.IsActive(PluginLab.FaultId));
        Assert.Null(await lab.Plugins.GetAsync(PluginLab.FaultId, ct));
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
