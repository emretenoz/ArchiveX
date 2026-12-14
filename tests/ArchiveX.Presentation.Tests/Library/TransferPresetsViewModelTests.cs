using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Presentation.Tests.Library;

/// <summary>
/// Phase 20 completion (ADR-167): with power tools on, the copy and move commands offer the user's copy or move presets, and a picked
/// folder can be saved as a preset. A preset only fills in the destination and the conflict choice; it never plans or runs anything.
/// </summary>
public sealed class TransferPresetsViewModelTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MemoryPresetStore _store = new();
    private readonly WorkflowPresetService _service;

    public TransferPresetsViewModelTests() => _service = new WorkflowPresetService(_store);

    public void Dispose() => _service.Dispose();

    // An absolute folder on this platform (the presets reader accepts only fully qualified paths).
    private static readonly string Arsiv = OperatingSystem.IsWindows() ? @"D:\Arşiv" : "/media/Arşiv";
    private static readonly string Yedek = OperatingSystem.IsWindows() ? @"E:\Yedek" : "/media/Yedek";

    private TransferPresetsViewModel Create(string language = "en-US") =>
        new(_service, new ResourceFileLocalizer(language), NullLogger<TransferPresetsViewModel>.Instance);

    [Fact]
    public async Task Only_presets_of_the_command_kind_with_a_folder_are_offered()
    {
        await _service.AddAsync("Arşive taşı", PresetKind.Move, null, Arsiv, ConflictPolicy.KeepBoth, Ct);
        await _service.AddAsync("Yedeğe kopyala", PresetKind.Copy, null, Yedek, ConflictPolicy.Skip, Ct);
        var vm = Create();

        await vm.LoadAsync(FileOperationKind.Move);
        var row = Assert.Single(vm.Presets);
        Assert.Equal("Arşive taşı", row.Name);
        Assert.True(vm.HasPresets);
        Assert.Equal("Move to…", vm.Title);

        await vm.LoadAsync(FileOperationKind.Copy);
        Assert.Equal("Yedeğe kopyala", Assert.Single(vm.Presets).Name);
        Assert.Equal("Copy to…", vm.Title);
    }

    [Fact]
    public async Task Using_a_preset_fills_in_its_folder_and_conflict_choice_only()
    {
        await _service.AddAsync("Arşive taşı", PresetKind.Move, null, Arsiv, ConflictPolicy.KeepBoth, Ct);
        var vm = Create();
        await vm.LoadAsync(FileOperationKind.Move);

        Assert.Equal(new TransferDestination(Arsiv, ConflictPolicy.KeepBoth), vm.Use(vm.Presets[0]));
        Assert.Equal(1, _store.Saves); // only the AddAsync above wrote; using a preset changes nothing
    }

    [Fact]
    public async Task A_preset_of_the_other_kind_is_refused_with_a_reason()
    {
        var copy = await _service.AddAsync("Yedeğe kopyala", PresetKind.Copy, null, Yedek, ConflictPolicy.Skip, Ct);
        var vm = Create();
        await vm.LoadAsync(FileOperationKind.Move);

        Assert.Null(vm.Use(new PresetRow(copy, copy.Name, "", true, "")));
        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal("This preset is not for this command.", vm.Message);
    }

    [Fact]
    public async Task A_picked_folder_is_saved_as_a_preset_of_the_command_kind()
    {
        var vm = Create("tr-TR");
        await vm.LoadAsync(FileOperationKind.Copy);
        Assert.False(vm.HasPresets);

        Assert.True(await vm.SaveAsync("  Yedek diski  ", Yedek, ConflictPolicy.Skip));

        var saved = Assert.Single(await _service.ListAsync(Ct), p => !p.BuiltIn);
        Assert.Equal("Yedek diski", saved.Name);
        Assert.Equal(PresetKind.Copy, saved.Kind);
        Assert.Equal(Yedek, saved.Destination);
        Assert.Null(saved.Rename);
        Assert.Equal(NoticeSeverity.Success, vm.MessageSeverity);
        Assert.Equal("Ön ayar kaydedildi: Yedek diski", vm.Message);
    }

    [Fact]
    public async Task A_blank_name_saves_nothing_and_an_invalid_folder_is_refused_with_a_reason()
    {
        var vm = Create();
        await vm.LoadAsync(FileOperationKind.Move);

        Assert.False(await vm.SaveAsync("   ", Arsiv, ConflictPolicy.Skip));
        Assert.Equal(string.Empty, vm.Message);

        Assert.False(await vm.SaveAsync("Kötü", @"..\..\Windows", ConflictPolicy.Skip));
        Assert.Equal(NoticeSeverity.Error, vm.MessageSeverity);
        Assert.Equal("The preset was not saved: A value is not allowed.", vm.Message);
        Assert.DoesNotContain(await _service.ListAsync(Ct), p => !p.BuiltIn);
    }

    [Fact]
    public void Only_copy_and_move_have_destination_presets()
    {
        Assert.Equal(PresetKind.Copy, TransferPresetsViewModel.PresetKindFor(FileOperationKind.Copy));
        Assert.Equal(PresetKind.Move, TransferPresetsViewModel.PresetKindFor(FileOperationKind.Move));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransferPresetsViewModel.PresetKindFor((FileOperationKind)99));
    }

    private sealed class MemoryPresetStore : IWorkflowPresetStore
    {
        private WorkflowConfiguration _configuration = new([]);

        public int Saves { get; private set; }

        public Task<WorkflowConfiguration> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_configuration);

        public Task SaveAsync(WorkflowConfiguration configuration, CancellationToken cancellationToken = default)
        {
            _configuration = configuration;
            Saves++;
            return Task.CompletedTask;
        }
    }
}
