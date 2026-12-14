using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;

namespace ArchiveX.Application.Tests;

/// <summary>
/// Phase 20 completion (ADR-168): format version 2 adds workflow presets (two to four rename, move or copy steps; a copy only last). The
/// reader stays strict; version 1 documents are still read, and a document without workflows is still written as version 1 so an older
/// ArchiveX can read it. A workflow's steps carry only the values the dialogs already accept: nothing in a step is executed.
/// </summary>
public sealed class WorkflowFormatTests
{
    // An absolute folder on this platform, as JSON text (the reader accepts only fully qualified paths).
    private static readonly string Folder = OperatingSystem.IsWindows() ? @"D:\\Arşiv" : "/media/Arşiv";
    private static readonly string FolderValue = OperatingSystem.IsWindows() ? @"D:\Arşiv" : "/media/Arşiv";

    private static string Doc(int version, string presets) =>
        "{ \"format\": \"archivex.workflows\", \"version\": " + version + ", \"presets\": [" + presets + "] }";

    private static string WorkflowJson(string steps, string extra = "") =>
        "{ \"id\": \"2b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a\", \"name\": \"Gezi düzeni\", \"kind\": \"workflow\"" + extra + ", \"steps\": [" + steps + "] }";

    private static string RenameStep => "{ \"kind\": \"rename\", \"rename\": { \"template\": \"Gezi {n}\" } }";

    private static string MoveStep => "{ \"kind\": \"move\", \"destination\": \"" + Folder + "\", \"conflictPolicy\": \"keepBoth\" }";

    private static string CopyStep => "{ \"kind\": \"copy\", \"destination\": \"" + Folder + "\" }";

    private static WorkflowProblem Refused(string json) =>
        Assert.Throws<WorkflowConfigurationException>(() => WorkflowConfigurationSerializer.Parse(json)).Problem;

    [Fact]
    public void A_workflow_round_trips_in_version_2()
    {
        var parsed = WorkflowConfigurationSerializer.Parse(Doc(2, WorkflowJson(RenameStep + "," + MoveStep + "," + CopyStep)));
        var w = Assert.Single(parsed.Presets);
        Assert.Equal(PresetKind.Workflow, w.Kind);
        Assert.Equal([PresetKind.Rename, PresetKind.Move, PresetKind.Copy], w.Steps!.Select(s => s.Kind));
        Assert.Equal("Gezi {n}", w.Steps![0].Rename!.Template);
        Assert.Equal((FolderValue, ConflictPolicy.KeepBoth), (w.Steps![1].Destination, w.Steps![1].Policy));
        Assert.Null(w.Rename);
        Assert.Null(w.Destination);

        var written = WorkflowConfigurationSerializer.Serialize(parsed);
        Assert.Contains("\"version\": 2", written, StringComparison.Ordinal);
        var again = Assert.Single(WorkflowConfigurationSerializer.Parse(written).Presets);
        Assert.Equal(w.Steps!.Select(s => (s.Kind, s.Destination, s.Policy)), again.Steps!.Select(s => (s.Kind, s.Destination, s.Policy)));
    }

    [Fact]
    public void Without_workflows_the_document_is_still_written_as_version_1()
    {
        var move = "{ \"id\": \"1b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a\", \"name\": \"Arşive taşı\", \"kind\": \"move\", \"destination\": \"" + Folder + "\" }";
        var written = WorkflowConfigurationSerializer.Serialize(WorkflowConfigurationSerializer.Parse(Doc(2, move)));
        Assert.Contains("\"version\": 1", written, StringComparison.Ordinal);
        Assert.Single(WorkflowConfigurationSerializer.Parse(written).Presets);
    }

    [Fact]
    public void Version_1_knows_no_workflows_and_no_steps()
    {
        Assert.Equal(WorkflowProblem.UnknownProperty, Refused(Doc(1, WorkflowJson(RenameStep + "," + MoveStep))));
        Assert.Equal(WorkflowProblem.InvalidValue, Refused(Doc(1, "{ \"id\": \"2b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a\", \"name\": \"x\", \"kind\": \"workflow\" }")));
        var moveWithSteps = "{ \"id\": \"1b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a\", \"name\": \"x\", \"kind\": \"move\", \"steps\": [] }";
        Assert.Equal(WorkflowProblem.UnknownProperty, Refused(Doc(1, moveWithSteps)));
    }

    [Fact]
    public void Steps_are_checked_completely()
    {
        Assert.Equal(WorkflowProblem.InvalidValue, Refused(Doc(2, WorkflowJson(CopyStep + "," + MoveStep))));          // copy not last
        Assert.Equal(WorkflowProblem.InvalidValue, Refused(Doc(2, WorkflowJson(MoveStep))));                            // one step
        Assert.Equal(WorkflowProblem.InvalidValue, Refused(Doc(2, WorkflowJson(string.Join(",", Enumerable.Repeat(MoveStep, 5))))));
        Assert.Equal(WorkflowProblem.MissingProperty, Refused(Doc(2, WorkflowJson(RenameStep + ",{ \"kind\": \"move\" }"))));
        Assert.Equal(WorkflowProblem.InvalidValue, Refused(Doc(2, WorkflowJson(RenameStep + ",{ \"kind\": \"workflow\" }")))); // no nesting
        Assert.Equal(WorkflowProblem.UnknownProperty, Refused(Doc(2, WorkflowJson(RenameStep + ",{ \"kind\": \"move\", \"destination\": \"" + Folder + "\", \"script\": \"x\" }"))));
        Assert.Equal(WorkflowProblem.UnknownProperty, Refused(Doc(2, WorkflowJson(RenameStep + "," + MoveStep, ", \"destination\": \"" + Folder + "\""))));
        Assert.Equal(WorkflowProblem.MissingProperty, Refused(Doc(2, "{ \"id\": \"2b8d7f5e-1d1c-4a8e-9b1a-2f3e4d5c6b7a\", \"name\": \"x\", \"kind\": \"workflow\" }")));
        Assert.Equal(WorkflowProblem.InvalidTemplate, Refused(Doc(2, WorkflowJson("{ \"kind\": \"rename\", \"rename\": { \"template\": \"{nope}\" } }," + MoveStep))));
        Assert.Equal(WorkflowProblem.InvalidValue, Refused(Doc(2, WorkflowJson(RenameStep + ",{ \"kind\": \"move\", \"destination\": \"..\\\\..\\\\Windows\" }"))));
    }

    [Fact]
    public void The_version_2_property_set_adds_only_steps()
    {
        var json = WorkflowConfigurationSerializer.Serialize(WorkflowConfigurationSerializer.Parse(Doc(2, WorkflowJson(RenameStep + "," + MoveStep))));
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
            "case conflictPolicy counterStart counterStep destination extensionCase format id keepRelatedTogether kind name order presets rename steps template version",
            string.Join(" ", names));
    }

    [Fact]
    public async Task Adding_a_workflow_validates_it_first()
    {
        using var service = new WorkflowPresetService(new Store());
        var ct = TestContext.Current.CancellationToken;
        WorkflowStep[] bad = [new() { Kind = PresetKind.Copy, Destination = FolderValue }, new() { Kind = PresetKind.Move, Destination = FolderValue }];
        await Assert.ThrowsAsync<WorkflowConfigurationException>(() => service.AddWorkflowAsync("x", bad, ct));
        Assert.DoesNotContain(await service.ListAsync(ct), p => p.Kind == PresetKind.Workflow);

        WorkflowStep[] good = [new() { Kind = PresetKind.Rename, Rename = new RenameSpec { Template = "{name}" } }, new() { Kind = PresetKind.Move, Destination = FolderValue }];
        var added = await service.AddWorkflowAsync("  Gezi  ", good, ct);
        Assert.Equal("Gezi", added.Name);
        Assert.Single(await service.ListAsync(ct), p => p.Kind == PresetKind.Workflow);
    }

    private sealed class Store : IWorkflowPresetStore
    {
        private WorkflowConfiguration _c = WorkflowConfiguration.Empty;

        public Task<WorkflowConfiguration> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_c);

        public Task SaveAsync(WorkflowConfiguration configuration, CancellationToken cancellationToken = default)
        {
            _c = configuration;
            return Task.CompletedTask;
        }
    }
}
