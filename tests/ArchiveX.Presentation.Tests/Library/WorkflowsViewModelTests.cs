using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>
/// Phase 20 completion (ADR-168): the workflow builder makes a workflow from presets the user already has (two to four steps, a copy only
/// last), explains in words why a workflow cannot be saved yet, and saving runs nothing. Workflows are listed to run; built-in rename
/// templates can be steps.
/// </summary>
public sealed class WorkflowsViewModelTests : IDisposable
{
    private static readonly string Folder = OperatingSystem.IsWindows() ? @"D:\Arşiv" : "/media/Arşiv";
    private static readonly string Backup = OperatingSystem.IsWindows() ? @"E:\Yedek" : "/media/Yedek";

    private readonly MemoryStore _store = new();
    private readonly WorkflowPresetService _service;

    public WorkflowsViewModelTests() => _service = new WorkflowPresetService(_store);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _service.Dispose();

    private async Task<WorkflowsViewModel> LoadedAsync(string language = "en-US")
    {
        await _service.AddAsync("Arşive taşı", PresetKind.Move, null, Folder, ConflictPolicy.KeepBoth, Ct);
        await _service.AddAsync("Yedeğe kopyala", PresetKind.Copy, null, Backup, ConflictPolicy.Skip, Ct);
        await _service.AddAsync("Klasörsüz taşı", PresetKind.Move, null, null, ConflictPolicy.Skip, Ct); // no folder: cannot be a step
        var vm = new WorkflowsViewModel(_service, new ResourceFileLocalizer(language), NullLogger<WorkflowsViewModel>.Instance);
        await vm.LoadAsync();
        return vm;
    }

    private static PresetRow Choice(WorkflowsViewModel vm, string name) => vm.StepChoices.Single(c => c.Name == name);

    [Fact]
    public async Task Step_choices_are_rename_presets_and_copy_or_move_presets_with_a_folder()
    {
        var vm = await LoadedAsync();

        Assert.Equal(3, vm.StepChoices.Count(c => c.Preset.Kind == PresetKind.Rename)); // the built-in templates
        Assert.Contains(vm.StepChoices, c => c.Name == "Arşive taşı");
        Assert.Contains(vm.StepChoices, c => c.Name == "Yedeğe kopyala");
        Assert.DoesNotContain(vm.StepChoices, c => c.Name == "Klasörsüz taşı");
        Assert.False(vm.HasWorkflows);
    }

    [Fact]
    public async Task The_builder_explains_why_a_workflow_cannot_be_saved_yet()
    {
        var vm = await LoadedAsync();
        Assert.False(vm.IsValid);
        Assert.Equal("A workflow needs at least 2 steps.", vm.ValidationText);

        vm.AddStep(Choice(vm, "Yedeğe kopyala"));
        vm.AddStep(Choice(vm, "Arşive taşı"));
        Assert.False(vm.IsValid);
        Assert.Equal("A copy can only be the last step.", vm.ValidationText);

        vm.MoveStepUp(1);
        Assert.True(vm.IsValid);
        Assert.Equal(string.Empty, vm.ValidationText);

        vm.AddStep(vm.StepChoices[0]);
        vm.AddStep(vm.StepChoices[1]);
        Assert.False(vm.CanAddStep);
        vm.AddStep(vm.StepChoices[2]); // ignored: four is the most
        Assert.Equal(4, vm.Steps.Count);
    }

    [Fact]
    public async Task Saving_stores_the_values_of_the_chosen_presets_and_lists_the_workflow()
    {
        var vm = await LoadedAsync("tr-TR");
        var rename = vm.StepChoices.First(c => c.Preset.Kind == PresetKind.Rename);
        vm.AddStep(rename);
        vm.AddStep(Choice(vm, "Arşive taşı"));

        Assert.True(await vm.SaveAsync("  Gezi düzeni  "));

        var stored = Assert.Single(_store.Current.Presets, p => p.Kind == PresetKind.Workflow);
        Assert.Equal("Gezi düzeni", stored.Name);
        Assert.Equal([PresetKind.Rename, PresetKind.Move], stored.Steps!.Select(s => s.Kind));
        Assert.Equal(rename.Preset.Rename, stored.Steps![0].Rename);
        Assert.Equal((Folder, ConflictPolicy.KeepBoth), (stored.Steps![1].Destination, stored.Steps![1].Policy));
        Assert.Equal("İş akışı kaydedildi: Gezi düzeni", vm.Message);
        Assert.Empty(vm.Steps);
        var listed = Assert.Single(vm.Workflows);
        Assert.StartsWith("İş akışı: ", listed.Description, StringComparison.Ordinal);
        Assert.Contains(" → ", listed.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_blank_name_or_an_invalid_workflow_saves_nothing()
    {
        var vm = await LoadedAsync();
        vm.AddStep(Choice(vm, "Arşive taşı"));
        Assert.False(await vm.SaveAsync("Tek adım"));
        vm.AddStep(Choice(vm, "Yedeğe kopyala"));
        Assert.False(await vm.SaveAsync("   "));
        Assert.DoesNotContain(_store.Current.Presets, p => p.Kind == PresetKind.Workflow);
    }

    private sealed class MemoryStore : IWorkflowPresetStore
    {
        public WorkflowConfiguration Current { get; private set; } = WorkflowConfiguration.Empty;

        public Task<WorkflowConfiguration> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task SaveAsync(WorkflowConfiguration configuration, CancellationToken cancellationToken = default)
        {
            Current = configuration;
            return Task.CompletedTask;
        }
    }
}
