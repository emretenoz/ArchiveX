using ArchiveX.Application.Plugins;
using ArchiveX.Plugin;

namespace ArchiveX.Plugins.Tests;

/// <summary>The permission decision and output validation as pure functions (the integration tests exercise the same code paths).</summary>
public sealed class GateTests
{
    private static readonly PluginManifest Manifest = PluginManifestParser.Parse(File.ReadAllBytes(Path.Combine(ManifestTests.RepositoryRoot(), "samples",
        "ArchiveX.Sample.MetadataClassifier", "archivex-plugin.json"))).Manifest!;

    private static PluginRecord Record(bool enabled = true, params string[] granted) => new()
    {
        Id = Manifest.Id,
        Version = "1.0.0",
        Folder = "1.0.0-x",
        PackageSha256 = new string('0', 64),
        ManifestJson = "{}",
        Files = [],
        InstalledUtc = DateTimeOffset.UnixEpoch,
        Enabled = enabled,
        Granted = granted.Length == 0 ? [PluginPermissions.ReadItems, PluginPermissions.WriteLabels] : granted,
    };

    private static readonly string[] ClassifyNeeds = [PluginPermissions.ReadItems, PluginPermissions.WriteLabels];

    [Fact]
    public void An_enabled_plugin_with_granted_permissions_may_call_its_extension() =>
        Assert.Null(PluginGate.Check(Record(), Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));

    [Fact]
    public void Each_refusal_reason_is_reported()
    {
        Assert.Equal(PluginRefusal.NotInstalled, PluginGate.Check(null, Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
        Assert.Equal(PluginRefusal.NotInstalled, PluginGate.Check(Record() with { State = PluginInstallState.RemovedDataKept }, Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
        Assert.Equal(PluginRefusal.NotEnabled, PluginGate.Check(Record(enabled: false), Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
        Assert.Equal(PluginRefusal.Quarantined, PluginGate.Check(Record() with { Quarantined = true }, Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
        Assert.Equal(PluginRefusal.NeedsApproval, PluginGate.Check(Record() with { NeedsApproval = true }, Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
        // Undeclared extension: the classifier sample is not an exporter.
        Assert.Equal(PluginRefusal.ExtensionNotDeclared, PluginGate.Check(Record(), Manifest, PluginExtensionTypes.MetadataExporter, [PluginPermissions.ReadItems]));
        // Undeclared permission: even if a (tampered) grant list contained it.
        Assert.Equal(PluginRefusal.PermissionNotDeclared, PluginGate.Check(Record(true, PluginPermissions.ReadItems, PluginPermissions.WriteLabels, PluginPermissions.WriteExport), Manifest,
            PluginExtensionTypes.MetadataClassifier, [PluginPermissions.WriteExport]));
        // Declared but not granted.
        Assert.Equal(PluginRefusal.PermissionNotGranted, PluginGate.Check(Record(true, PluginPermissions.ReadItems), Manifest, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
        Assert.Equal(PluginRefusal.NotCompatible, PluginGate.Check(Record(), Manifest with { Contract = new ContractRequirement(2, 0) }, PluginExtensionTypes.MetadataClassifier, ClassifyNeeds));
    }

    [Fact]
    public void Grants_must_cover_required_and_stay_within_declared()
    {
        Assert.Null(PluginGate.ValidateGrants(Manifest, ClassifyNeeds));
        Assert.Null(PluginGate.ValidateGrants(Manifest, [.. ClassifyNeeds, PluginPermissions.ReadTags]));
        Assert.StartsWith("required:", PluginGate.ValidateGrants(Manifest, [PluginPermissions.ReadItems]), StringComparison.Ordinal);
        Assert.StartsWith("not-declared:", PluginGate.ValidateGrants(Manifest, [.. ClassifyNeeds, PluginPermissions.WriteExport]), StringComparison.Ordinal);
    }

    [Fact]
    public void Tags_are_removed_without_the_tag_permission()
    {
        CatalogItem[] items = [new(Guid.NewGuid(), "a", "jpg", "image", 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, ["secret-tag"])];
        Assert.Null(PluginGate.Restrict(items, ClassifyNeeds)[0].Tags);
        Assert.Equal(["secret-tag"], PluginGate.Restrict(items, [.. ClassifyNeeds, PluginPermissions.ReadTags])[0].Tags);
    }

    private static readonly CatalogItem[] Request = [.. Enumerable.Range(0, 3).Select(i => new CatalogItem(Guid.NewGuid(), "n" + i, "", "other", 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, false, null))];

    [Fact]
    public void Valid_labels_are_trimmed_and_deduplicated()
    {
        var result = PluginOutputValidator.Labels([new ItemLabels(Request[0].Id, [" a ", "A", "b"])], Request);
        Assert.Equal(["a", "b"], result[0].Labels);
    }

    [Fact]
    public void Invalid_label_answers_are_rejected_entirely()
    {
        void Rejected(IReadOnlyList<ItemLabels>? answer) =>
            Assert.Equal(PluginFailureKind.InvalidOutput, Assert.Throws<PluginHostException>(() => PluginOutputValidator.Labels(answer, Request)).Kind);

        Rejected(null);
        Rejected([new ItemLabels(Guid.NewGuid(), ["x"])]);
        Rejected([new ItemLabels(Request[0].Id, ["x"]), new ItemLabels(Request[0].Id, ["y"])]);
        Rejected([new ItemLabels(Request[0].Id, [.. Enumerable.Range(0, ClassifierLimits.MaxLabelsPerItem + 1).Select(i => "l" + i)])]);
        Rejected([new ItemLabels(Request[0].Id, [new string('x', ClassifierLimits.MaxLabelLength + 1)])]);
        Rejected([new ItemLabels(Request[0].Id, ["bell\u0007"])]);
        Rejected([new ItemLabels(Request[0].Id, ["rtl\u202Eoverride"])]);
        Rejected([new ItemLabels(Request[0].Id, ["  "])]);
        Rejected([.. Request.Select(r => new ItemLabels(r.Id, ["x"])), new ItemLabels(Guid.NewGuid(), ["x"])]);
    }

    [Fact]
    public void Export_text_is_bounded_and_well_formed()
    {
        long total = 0;
        Assert.Equal("ok", PluginOutputValidator.ExportText("ok", ref total));
        Assert.Throws<PluginHostException>(() => PluginOutputValidator.ExportText("nul\0", ref total));
        Assert.Throws<PluginHostException>(() => PluginOutputValidator.ExportText("\uD800x", ref total));
        Assert.Throws<PluginHostException>(() => PluginOutputValidator.ExportText(new string('x', ExportLimits.MaxChunkChars + 1), ref total));
        total = ExportLimits.MaxTotalChars - 1;
        Assert.Throws<PluginHostException>(() => PluginOutputValidator.ExportText("xx", ref total));
    }

    [Theory]
    [InlineData("C:\\Users\\someone\\secret.txt", "redacted")]
    [InlineData("failed for someone@example", "redacted")]
    [InlineData("", "unspecified")]
    [InlineData("files-changed", "files-changed")]
    public void Failure_details_are_redacted_to_tokens(string detail, string expected) => Assert.Equal(expected, PluginService.Redact(detail));
}
