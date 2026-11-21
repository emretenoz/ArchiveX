using ArchiveX.Application.Plugins;
using ArchiveX.Domain.Jobs;
using ArchiveX.Plugin;

namespace ArchiveX.Plugins.Tests;

/// <summary>Both example plugins, built against the SDK, installed from their packages and run in the real restricted host.</summary>
[Collection(PluginProcessGroup.Name)]
public sealed class ExamplePluginTests
{
    [Fact]
    public async Task Classifier_installs_disabled_then_labels_the_library_after_explicit_enable()
    {
        using var lab = await PluginLab.CreateAsync();
        var ids = await lab.AddItemsAsync(7);
        var record = await lab.InstallAsync(PluginLab.ClassifierPackage);
        Assert.False(record.Enabled);
        Assert.Empty(record.Granted);
        Assert.Equal(PluginStatus.Disabled, (await lab.Plugins.GetAsync(PluginLab.ClassifierId, TestContext.Current.CancellationToken))!.Status);

        // Installed but not enabled: the job is refused at the boundary and nothing is written.
        var refused = await lab.ClassifyAsync(PluginLab.ClassifierId);
        Assert.Equal(JobState.Failed, refused.State);
        Assert.Empty(await lab.LabelsOfAsync(ids[0]));

        await lab.EnableAsync(PluginLab.ClassifierId, PluginPermissions.ReadItems, PluginPermissions.WriteLabels);
        var job = await lab.ClassifyAsync(PluginLab.ClassifierId);
        Assert.Equal(JobState.Completed, job.State);

        var labels = (await lab.LabelsOfAsync(ids[0])).Select(l => l.Label).ToArray();
        Assert.Contains("kind:image", labels);
        Assert.Contains("size:small", labels);
        Assert.DoesNotContain("tagged", labels); // tag permission not granted: the plugin never saw tags
        Assert.All(await lab.LabelsOfAsync(ids[0]), l => Assert.Equal(PluginLab.ClassifierId, l.PluginId));
        var (items, top) = await lab.PluginCatalog.ReadLabelSummaryAsync(PluginLab.ClassifierId, 10, TestContext.Current.CancellationToken);
        Assert.Equal(7, items);
        Assert.Contains(top, t => t.Label == "kind:video");

        // The plugin wrote its own data file (only place it can write).
        Assert.True(File.Exists(Path.Combine(lab.Layout.DataFolder(PluginLab.ClassifierId), "classifier-state.json")));
    }

    [Fact]
    public async Task Classifier_sees_tags_only_with_the_optional_permission()
    {
        using var lab = await PluginLab.CreateAsync();
        var ids = await lab.AddItemsAsync(2);
        var tag = await lab.Library.Tags.CreateAsync("Holiday", cancellationToken: TestContext.Current.CancellationToken);
        await lab.Library.Tags.AssignAsync(tag.Id, [ids[0]], TestContext.Current.CancellationToken);
        await lab.InstallAndEnableClassifierAsync(PluginPermissions.ReadTags);
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        Assert.Contains("tagged", (await lab.LabelsOfAsync(ids[0])).Select(l => l.Label));
        Assert.Contains("untagged", (await lab.LabelsOfAsync(ids[1])).Select(l => l.Label));

        // Revoking the optional permission takes effect for the next run.
        Assert.True(await lab.Plugins.RevokeAsync(PluginLab.ClassifierId, PluginPermissions.ReadTags, TestContext.Current.CancellationToken));
        Assert.Equal(JobState.Completed, (await lab.ClassifyAsync(PluginLab.ClassifierId)).State);
        Assert.DoesNotContain("tagged", (await lab.LabelsOfAsync(ids[0])).Select(l => l.Label));
    }

    [Fact]
    public async Task Exporter_writes_csv_to_the_chosen_file_only()
    {
        using var lab = await PluginLab.CreateAsync();
        await lab.AddItemsAsync(3, "=cmd");
        await lab.InstallAsync(PluginLab.ExporterPackage);
        await lab.EnableAsync(PluginLab.ExporterId, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var destination = lab.Directory.Combine("export.csv");
        var result = await lab.Library.Get<PluginExportService>().ExportAsync(PluginLab.ExporterId, PluginItemScope.All, destination, null, TestContext.Current.CancellationToken);
        Assert.Equal(3, result.Items);
        var lines = await File.ReadAllLinesAsync(destination, TestContext.Current.CancellationToken);
        Assert.Equal("id,name,extension,kind,size_bytes,added_utc,modified_utc,favorite", lines[0]);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("'=cmd", lines[1].Split(',')[1], StringComparison.Ordinal); // formula guard
        Assert.Empty(Directory.GetFiles(lab.Directory.Path, "*.partial"));
    }

    [Fact]
    public void Classifier_rules_are_deterministic()
    {
        var item = new CatalogItem(Guid.NewGuid(), "a.jpg", "jpg", "image", 2L * 1024 * 1024, DateTimeOffset.UnixEpoch, new DateTimeOffset(2024, 3, 1, 0, 0, 0, TimeSpan.Zero), true, ["x"]);
        Assert.Equal(["kind:image", "size:medium", "year:2024", "favorite", "tagged"], Sample.MetadataClassifier.ClassifierPlugin.Classify(item, useTags: true));
        Assert.Equal(["kind:image", "size:medium", "year:2024", "favorite"], Sample.MetadataClassifier.ClassifierPlugin.Classify(item, useTags: false));
    }

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [InlineData("=SUM(A1)", "'=SUM(A1)")]
    [InlineData("@x", "'@x")]
    [InlineData("line\nbreak", "\"line\nbreak\"")]
    public void Exporter_quotes_and_guards_cells(string value, string expected) =>
        Assert.Equal(expected, Sample.MetadataExporter.CsvExporterPlugin.Cell(value));
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PluginProcessGroup
{
    public const string Name = "plugin processes";
}
