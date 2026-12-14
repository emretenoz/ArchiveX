using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;

namespace ArchiveX.Application.Tests;

/// <summary>
/// Phase 20 pure logic: the naming template (closed token set, validated arguments, letter case per culture, extension never changed)
/// and the workflow configuration format (versioned, strictly validated, cannot carry code).
/// </summary>
public sealed class RenameTemplateTests
{
    private static readonly DateTime Taken = new(2025, 7, 14, 18, 30, 5);

    private static string? Apply(string template, string file = "IMG_0042.JPG", long counter = 7, Func<RenameSpec, RenameSpec>? configure = null,
        DateTime? taken = null, int? width = 4000)
    {
        var spec = new RenameSpec { Template = template };
        spec = configure?.Invoke(spec) ?? spec;
        return RenameTemplate.Parse(spec.Template).Apply(spec, new RenameInput(file, "Kapadokya", new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero), taken, width, 3000, counter));
    }

    [Theory]
    [InlineData("{name}", "IMG_0042.JPG")]
    [InlineData("Gezi {n}", "Gezi 7.JPG")]
    [InlineData("Gezi {n:4}", "Gezi 0007.JPG")]
    [InlineData("{folder}-{n:2}", "Kapadokya-07.JPG")]
    [InlineData("{width}x{height} {name}", "4000x3000 IMG_0042.JPG")]
    [InlineData("{ext} {name}", "JPG IMG_0042.JPG")]
    [InlineData("{{n}} {n}", "{n} 7.JPG")]
    [InlineData("{ NAME }", "IMG_0042.JPG")]
    public void Tokens_expand_and_the_extension_is_kept(string template, string expected) => Assert.Equal(expected, Apply(template));

    [Fact]
    public void Dates_use_validated_formats_and_missing_values_are_never_guessed()
    {
        Assert.Equal("2025-07-14.JPG", Apply("{taken}", taken: Taken));
        Assert.Equal("2025_07_14 18.30.05.JPG", Apply("{taken:yyyy_MM_dd HH.mm.ss}", taken: Taken));
        Assert.Null(Apply("{taken}", taken: null));           // no capture date: the row is skipped, not dated "today"
        Assert.Null(Apply("{width}", width: null));
        Assert.Matches(@"^\d{4}\.JPG$", Apply("{modified:yyyy}")!);
    }

    [Theory]
    [InlineData("", TemplateProblem.Empty)]
    [InlineData("   ", TemplateProblem.Empty)]
    [InlineData("a/b", TemplateProblem.InvalidCharacter)]
    [InlineData("a\\b", TemplateProblem.InvalidCharacter)]
    [InlineData("a:b", TemplateProblem.InvalidCharacter)]
    [InlineData("a*?\"<>|", TemplateProblem.InvalidCharacter)]
    [InlineData("tab\there", TemplateProblem.InvalidCharacter)]
    [InlineData("{name", TemplateProblem.UnclosedBrace)]
    [InlineData("name}", TemplateProblem.StrayBrace)]
    [InlineData("{exec}", TemplateProblem.UnknownToken)]
    [InlineData("{env:USERPROFILE}", TemplateProblem.UnknownToken)]
    [InlineData("{name:x}", TemplateProblem.BadArgument)]
    [InlineData("{n:0}", TemplateProblem.BadArgument)]
    [InlineData("{n:10}", TemplateProblem.BadArgument)]
    [InlineData("{taken:yyyy/MM/dd}", TemplateProblem.BadArgument)]
    [InlineData("{taken:HH:mm}", TemplateProblem.BadArgument)]
    [InlineData("{modified:'literal'}", TemplateProblem.BadArgument)]
    [InlineData("{taken:-}", TemplateProblem.BadArgument)]
    public void Bad_templates_are_refused_with_a_reason(string template, TemplateProblem problem) =>
        Assert.Equal(problem, Assert.Throws<RenameTemplateException>(() => RenameTemplate.Parse(template)).Problem);

    [Fact]
    public void Templates_and_specs_are_bounded()
    {
        Assert.Equal(TemplateProblem.TooLong, Assert.Throws<RenameTemplateException>(() => RenameTemplate.Parse(new string('a', 256))).Problem);
        Assert.Equal(TemplateProblem.BadCounter, Assert.Throws<RenameTemplateException>(() => RenameTemplate.ValidateSpec(new RenameSpec { Template = "x", CounterStep = 0 })).Problem);
        Assert.Equal(TemplateProblem.BadCounter, Assert.Throws<RenameTemplateException>(() => RenameTemplate.ValidateSpec(new RenameSpec { Template = "x", CounterStart = -1 })).Problem);
        Assert.Equal(TemplateProblem.BadFind, Assert.Throws<RenameTemplateException>(() => RenameTemplate.ValidateSpec(new RenameSpec { Template = "x", Find = "a", Replace = "/" })).Problem);
        Assert.Equal(TemplateProblem.BadArgument, Assert.Throws<RenameTemplateException>(() => RenameTemplate.ValidateSpec(new RenameSpec { Template = "x", CultureName = "xx-NOPE" })).Problem);
        RenameTemplate.ValidateSpec(new RenameSpec { Template = "Gezi {n:3}", CultureName = "tr-TR" });
    }

    [Fact]
    public void Find_replace_and_letter_case_apply_to_the_name_only()
    {
        Assert.Equal("img-0042.JPG", Apply("{name}", configure: s => s with { Find = "_", Replace = "-", Case = NameCase.Lower }));
        Assert.Equal("IMG_0042.JPG", Apply("{name}", configure: s => s with { Find = "img", Replace = "x", MatchCase = true }));
        Assert.Equal("x_0042.JPG", Apply("{name}", configure: s => s with { Find = "img", Replace = "x" }));
        Assert.Equal("IMG_0042.jpg", Apply("{name}", configure: s => s with { ExtensionCase = ExtensionCase.Lower }));
        Assert.Equal("Iğdır Yaylası.JPG", Apply("{name}", file: "ığdır yaylası.JPG", configure: s => s with { Case = NameCase.Title, CultureName = "tr-TR" }));
        Assert.Equal("İZMİR.JPG", Apply("{name}", file: "izmir.JPG", configure: s => s with { Case = NameCase.Upper, CultureName = "tr-TR" }));
        Assert.Equal("IZMIR.JPG", Apply("{name}", file: "izmir.JPG", configure: s => s with { Case = NameCase.Upper }));
    }

    [Fact]
    public void Unicode_names_are_not_normalized_or_altered()
    {
        var decomposed = "c\u0327ic\u0327ek.png"; // "çiçek" in decomposed form (as macOS writes it)
        Assert.Equal(decomposed, Apply("{name}", file: decomposed));
        Assert.Equal("😀 日本 ü.png", Apply("😀 日本 {name}", file: "ü.png"));
    }
}

public sealed class WorkflowConfigurationTests
{
    private const string Valid = """
        {
          "format": "archivex.workflows",
          "version": 1,
          "presets": [
            {
              "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a",
              "name": "Gezi fotoğrafları",
              "kind": "rename",
              "rename": { "template": "Gezi {taken:yyyy-MM-dd} {n:3}", "case": "title", "extensionCase": "lower", "counterStart": 1, "counterStep": 1,
                          "order": "taken", "keepRelatedTogether": true, "culture": "tr-TR" },
              "conflictPolicy": "keepBoth"
            },
            { "id": "1b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "Arşive taşı", "kind": "move", "destination": "D:\\Arşiv" }
          ]
        }
        """;

    [Fact]
    public void A_valid_document_round_trips()
    {
        var parsed = WorkflowConfigurationSerializer.Parse(Valid);
        Assert.Equal(2, parsed.Presets.Count);
        var rename = parsed.Presets[0];
        Assert.Equal(PresetKind.Rename, rename.Kind);
        Assert.Equal(ConflictPolicy.KeepBoth, rename.Policy);
        Assert.Equal(NameCase.Title, rename.Rename!.Case);
        Assert.Equal(RenameOrder.Taken, rename.Rename.Order);
        Assert.Equal("tr-TR", rename.Rename.CultureName);
        Assert.Equal(@"D:\Arşiv", parsed.Presets[1].Destination);

        var again = WorkflowConfigurationSerializer.Parse(WorkflowConfigurationSerializer.Serialize(parsed));
        Assert.Equal(parsed.Presets, again.Presets);
    }

    [Theory]
    [InlineData("""{ "format": "archivex.workflows", "version": 3, "presets": [] }""", WorkflowProblem.UnsupportedVersion)]
    [InlineData("""{ "format": "archivex.workflows", "version": 0, "presets": [] }""", WorkflowProblem.UnsupportedVersion)]
    [InlineData("""{ "format": "archivex.workflows", "presets": [] }""", WorkflowProblem.MissingProperty)]
    [InlineData("""{ "format": "other", "version": 1, "presets": [] }""", WorkflowProblem.WrongFormat)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [], "script": "Remove-Item C:\\ -Recurse" }""", WorkflowProblem.UnknownProperty)]
    [InlineData("""{ "$type": "System.Diagnostics.Process", "format": "archivex.workflows", "version": 1, "presets": [] }""", WorkflowProblem.UnknownProperty)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "rename", "rename": { "template": "{name}", "onRun": "calc.exe" } } ] }""", WorkflowProblem.UnknownProperty)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "rename", "rename": { "template": "{exec:calc}" } } ] }""", WorkflowProblem.InvalidTemplate)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "delete" } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "move", "conflictPolicy": "replace" } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "move", "destination": "\\\\.\\PhysicalDrive0" } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "move", "destination": "..\\..\\Windows" } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "rename" } ] }""", WorkflowProblem.MissingProperty)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "not-a-guid", "name": "x", "kind": "copy" } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "", "kind": "copy" } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "copy", "rename": { "template": "a" } } ] }""", WorkflowProblem.UnknownProperty)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "copy" }, { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "y", "kind": "copy" } ] }""", WorkflowProblem.DuplicateId)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "rename", "rename": { "template": "a", "counterStart": "1; DROP TABLE" } } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [ { "id": "0b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a", "name": "x", "kind": "rename", "rename": { "template": "a", "case": "Upper" } } ] }""", WorkflowProblem.InvalidValue)]
    [InlineData("""{ "format": "archivex.workflows", "version": 1, "presets": [], }""", WorkflowProblem.NotJson)]
    [InlineData("""{ "format": "archivex.workflows", /* comment */ "version": 1, "presets": [] }""", WorkflowProblem.NotJson)]
    [InlineData("""[ "archivex.workflows" ]""", WorkflowProblem.InvalidValue)]
    [InlineData("not json", WorkflowProblem.NotJson)]
    public void Invalid_or_unknown_content_is_refused_not_ignored(string json, WorkflowProblem problem) =>
        Assert.Equal(problem, Assert.Throws<WorkflowConfigurationException>(() => WorkflowConfigurationSerializer.Parse(json)).Problem);

    [Fact]
    public void Size_count_and_nesting_are_bounded()
    {
        var big = "{ \"format\": \"archivex.workflows\", \"version\": 1, \"presets\": [], \"x\": \"" + new string('a', WorkflowConfiguration.MaxBytes) + "\" }";
        Assert.Equal(WorkflowProblem.TooLarge, Assert.Throws<WorkflowConfigurationException>(() => WorkflowConfigurationSerializer.Parse(big)).Problem);
        var many = "{ \"format\": \"archivex.workflows\", \"version\": 1, \"presets\": [" +
            string.Join(",", Enumerable.Range(0, WorkflowConfiguration.MaxPresets + 1).Select(i => $"{{ \"id\": \"{Guid.NewGuid()}\", \"name\": \"p{i}\", \"kind\": \"copy\" }}")) + "] }";
        Assert.Equal(WorkflowProblem.TooManyPresets, Assert.Throws<WorkflowConfigurationException>(() => WorkflowConfigurationSerializer.Parse(many)).Problem);
        var deep = "{ \"format\": \"archivex.workflows\", \"version\": 1, \"presets\": [" + new string('[', 20) + new string(']', 20) + "] }";
        Assert.Equal(WorkflowProblem.NotJson, Assert.Throws<WorkflowConfigurationException>(() => WorkflowConfigurationSerializer.Parse(deep)).Problem);
    }

    [Fact]
    public void The_format_is_closed_every_property_is_data_of_a_known_type()
    {
        // The schema has no property that names a program, a script, a command line or a type: everything is plain data the dialogs
        // already accept. This test lists the whole property set so that adding one is a reviewed change (ADR-153).
        var json = WorkflowConfigurationSerializer.Serialize(WorkflowConfigurationSerializer.Parse(Valid));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(System.Text.Json.JsonElement e)
        {
            if (e.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    names.Add(p.Name);
                    Walk(p.Value);
                }
            }
            else if (e.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var x in e.EnumerateArray())
                {
                    Walk(x);
                }
            }
        }

        Walk(doc.RootElement);
        Assert.Equal(
            "case conflictPolicy counterStart counterStep culture destination extensionCase format id keepRelatedTogether kind name order presets rename template version",
            string.Join(" ", names));
    }

    [Fact]
    public void Built_in_templates_are_valid_and_not_exported()
    {
        foreach (var t in WorkflowTemplates.BuiltIn)
        {
            WorkflowConfigurationSerializer.Validate(t);
            Assert.True(t.BuiltIn);
        }

        var exported = WorkflowConfigurationSerializer.Parse(WorkflowConfigurationSerializer.Serialize(new WorkflowConfiguration(WorkflowTemplates.BuiltIn)));
        Assert.Empty(exported.Presets);
    }

    private sealed class MemoryStore : IWorkflowPresetStore
    {
        public WorkflowConfiguration Current { get; private set; } = WorkflowConfiguration.Empty;

        public int Saves { get; private set; }

        public Task<WorkflowConfiguration> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task SaveAsync(WorkflowConfiguration configuration, CancellationToken cancellationToken = default)
        {
            Current = configuration;
            Saves++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Import_validates_the_whole_document_before_changing_anything()
    {
        var store = new MemoryStore();
        using var service = new WorkflowPresetService(store);
        await service.AddAsync("Benim", PresetKind.Rename, new RenameSpec { Template = "{name} {n}" }, null, ConflictPolicy.Skip, TestContext.Current.CancellationToken);
        Assert.Equal(1, store.Saves);

        var bad = Valid.Replace("\"order\": \"taken\"", "\"order\": \"taken\", \"run\": \"x\"", StringComparison.Ordinal);
        await Assert.ThrowsAsync<WorkflowConfigurationException>(() => service.ImportAsync(bad, TestContext.Current.CancellationToken));
        Assert.Equal(1, store.Saves);   // a refused document changes nothing
        Assert.Single(store.Current.Presets);

        Assert.Equal(2, await service.ImportAsync(Valid, TestContext.Current.CancellationToken));
        Assert.Equal(3, store.Current.Presets.Count);
        Assert.Equal(2, await service.ImportAsync(Valid, TestContext.Current.CancellationToken)); // imported presets get new ids: never replace
        Assert.Equal(5, store.Current.Presets.Select(p => p.Id).Distinct().Count());
        var listed = await service.ListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(WorkflowTemplates.BuiltIn.Count + 5, listed.Count);
        Assert.True(await service.DeleteAsync(store.Current.Presets[0].Id, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<WorkflowConfigurationException>(() =>
            service.AddAsync("", PresetKind.Copy, null, null, ConflictPolicy.Skip, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<WorkflowConfigurationException>(() =>
            service.AddAsync("Kötü", PresetKind.Rename, new RenameSpec { Template = "{nope}" }, null, ConflictPolicy.Skip, TestContext.Current.CancellationToken));
    }
}
