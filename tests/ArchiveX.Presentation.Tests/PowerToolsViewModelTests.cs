using ArchiveX.App.ViewModels;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>
/// Phase 20 UI flows on a real library (ADR-151 … ADR-154): with power tools off, the interface offers what it offered before Phase 20
/// (same preview sentences, no undo, no rename); with them on, operations without a reversal path need an explicit acknowledgement,
/// a bulk rename is previewed old → new and approved, the Operations page undoes and redoes it (each a previewed plan), and the
/// history says what can still be undone. Dialog validation and presets are localized (en-US, tr-TR).
/// </summary>
public class PowerToolsViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(PresentationHost Host, string Source, string Outside, Guid[] Items)> SetupAsync(bool advanced, string language = "en-US")
    {
        var host = await PresentationHost.CreateAsync(language: language);
        await host.Get<ISettingsService>().UpdateAsync(s => s with { AdvancedFeaturesEnabled = advanced }, Ct);
        var source = host.Library.Directory.Combine("Fotoğraflar");
        var outside = host.Library.Directory.Combine("Dışarı");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(source, "IMG_0001.jpg"), "bir");
        File.WriteAllText(Path.Combine(source, "IMG_0002.jpg"), "iki");
        var registered = await host.Get<ISourceService>().RegisterAsync(source, null, Ct);
        await host.Get<IFolderScanner>().ScanAsync(registered.Id, null, Ct);
        var items = new List<Guid>();
        foreach (var name in new[] { "IMG_0001.jpg", "IMG_0002.jpg" })
        {
            items.Add((await host.Library.Catalog.FindByPathAsync(Path.Combine(source, name), Ct))!.Id);
        }

        return (host, source, outside, [.. items]);
    }

    private static async Task RunAsync(PresentationHost host, FileOperationPreview preview)
    {
        var scheduler = host.Get<JobScheduler>();
        var (started, message) = await host.Get<FileOperationLauncher>().ApproveAsync(preview);
        Assert.True(started, message);
        var record = await host.Get<IFileOperationService>().GetAsync(preview.Plan.Id, Ct);
        await scheduler.WaitForSettledAsync(record!.JobId!.Value, Ct);
    }

    [Fact]
    public async Task With_power_tools_off_the_interface_is_as_before_Phase_20()
    {
        var (host, _, outside, items) = await SetupAsync(advanced: false);
        using var _h = host;
        var scheduler = host.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);

        Assert.False(host.Get<LibraryViewModel>().ShowPowerTools);
        var preview = (await host.Get<FileOperationLauncher>().PlanTransferAsync(FileOperationKind.Copy, items, outside, ConflictPolicy.Skip)).Preview!;
        Assert.False(preview.RequiresAcknowledgement);
        Assert.Contains(preview.Lines, l => l == "A finished copy cannot be undone in ArchiveX; the copies can be removed like any other files."); // the Phase 19 sentence
        Assert.DoesNotContain(preview.Lines, l => l.Contains("Operations page while", StringComparison.Ordinal));
        await RunAsync(host, preview);

        var operations = host.Get<FileOperationsViewModel>();
        await operations.LoadAsync();
        var row = Assert.Single(operations.Operations);
        Assert.False(operations.ShowPowerTools);
        Assert.False(row.CanUndo);
        Assert.False(row.HasUndoState);
        Assert.Equal(row.Title + ", " + row.StatusText + ", " + row.CountsText, row.AutomationName); // spoken text unchanged
        Assert.Null(await operations.PlanUndoAsync(row));
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task With_power_tools_on_an_operation_without_a_reversal_path_needs_an_acknowledgement()
    {
        var (host, _, outside, items) = await SetupAsync(advanced: true);
        using var _h = host;
        var preview = (await host.Get<FileOperationLauncher>().PlanTransferAsync(FileOperationKind.Copy, items, outside, ConflictPolicy.Skip)).Preview!;

        Assert.Equal(Reversibility.NotReversible, preview.Reversibility);
        Assert.True(preview.RequiresAcknowledgement);
        Assert.Equal("I understand that this cannot be undone in ArchiveX", preview.AcknowledgementText);
        Assert.Contains(preview.Lines, l => l.StartsWith("This cannot be undone in ArchiveX.", StringComparison.Ordinal));

        var rename = (await host.Get<FileOperationLauncher>().PlanRenameAsync(items, new RenameSpec { Template = "Gezi {n:2}" }, ConflictPolicy.Skip)).Preview!;
        Assert.Equal(Reversibility.Reversible, rename.Reversibility);
        Assert.False(rename.RequiresAcknowledgement); // it can be undone, so one approval is enough
        Assert.Contains(rename.Lines, l => l.Contains("can be undone on the Operations page", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bulk_rename_is_previewed_approved_undone_and_redone_from_the_Operations_page()
    {
        var (host, source, _, items) = await SetupAsync(advanced: true);
        using var _h = host;
        var scheduler = host.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var launcher = host.Get<FileOperationLauncher>();

        var preview = (await launcher.PlanRenameAsync(items, new RenameSpec { Template = "Gezi {n:2}" }, ConflictPolicy.Skip)).Preview!;
        Assert.Equal("Rename 2 file(s)?", preview.Title);
        Assert.Equal("Rename 2 file(s)", preview.PrimaryText);
        Assert.Equal([("IMG_0001.jpg", "Gezi 01.jpg"), ("IMG_0002.jpg", "Gezi 02.jpg")], preview.Rows.Select(r => (r.Name, r.Detail)));
        Assert.All(preview.Rows, r => Assert.Equal("Rename", r.Action));
        Assert.True(File.Exists(Path.Combine(source, "IMG_0001.jpg"))); // the preview changed nothing
        await RunAsync(host, preview);
        Assert.True(File.Exists(Path.Combine(source, "Gezi 01.jpg")));

        var operations = host.Get<FileOperationsViewModel>();
        await operations.LoadAsync();
        var row = Assert.Single(operations.Operations);
        Assert.True(row.CanUndo);
        Assert.Equal("Undo…", row.UndoText);
        Assert.Equal("Can be undone while the files stay unchanged", row.UndoStateText);
        Assert.Contains("Can be undone", row.AutomationName, StringComparison.Ordinal);

        var undo = (await operations.PlanUndoAsync(row))!.Preview!;
        Assert.Equal("Undo: rename 2 file(s) back?", undo.Title);
        Assert.Contains(undo.Lines, l => l.Contains("This undo can itself be undone", StringComparison.Ordinal));
        await RunAsync(host, undo);
        Assert.True(File.Exists(Path.Combine(source, "IMG_0001.jpg")));
        Assert.False(File.Exists(Path.Combine(source, "Gezi 01.jpg")));

        await operations.LoadAsync();
        var renamed = operations.Operations.Single(o => o.Id == preview.Plan.Id);
        Assert.False(renamed.CanUndo);
        Assert.Equal("Undone", renamed.UndoStateText);
        var undoRow = operations.Operations.Single(o => o.Id == undo.Plan.Id);
        Assert.Equal("Redo…", undoRow.UndoText);

        var redo = (await operations.PlanRedoAsync(renamed))!.Preview!; // Ctrl+Y on the undone rename
        Assert.Equal("Redo: rename 2 file(s) again?", redo.Title);
        await RunAsync(host, redo);
        Assert.True(File.Exists(Path.Combine(source, "Gezi 02.jpg")));
        await operations.LoadAsync();
        Assert.Equal("Redone", operations.Operations.Single(o => o.Id == undo.Plan.Id).UndoStateText);
        Assert.Contains(operations.Operations, o => o.Title.StartsWith("Redo of 2", StringComparison.Ordinal));
        await scheduler.StopAsync(Ct);
    }

    [Fact]
    public async Task The_Turkish_rename_preview_and_undo_state_are_translated()
    {
        var (host, _, _, items) = await SetupAsync(advanced: true, language: "tr-TR");
        using var _h = host;
        var preview = (await host.Get<FileOperationLauncher>().PlanRenameAsync(items, new RenameSpec { Template = "İzmir {n}", CultureName = "tr-TR" }, ConflictPolicy.Skip)).Preview!;
        Assert.Equal("2 dosya yeniden adlandırılsın mı?", preview.Title);
        Assert.Equal("Yeniden adlandır", preview.Rows[0].Action);
        Assert.Contains(preview.Lines, l => l.Contains("İşlemler sayfasında geri alınabilir", StringComparison.Ordinal));

        var refused = await host.Get<FileOperationLauncher>().PlanRenameAsync(items, new RenameSpec { Template = "{yok}" }, ConflictPolicy.Skip);
        Assert.Null(refused.Preview);
        Assert.StartsWith("Adlandırma şablonu kullanılamıyor. Bilinmeyen simge.", refused.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en-US", "Unknown token.", "Example: IMG_0042.jpg → Gezi 001.jpg")]
    [InlineData("tr-TR", "Bilinmeyen simge.", "Örnek: IMG_0042.jpg → Gezi 001.jpg")]
    public async Task The_rename_dialog_validates_as_the_user_types_and_shows_an_example(string language, string error, string example)
    {
        using var host = await PresentationHost.CreateAsync(language: language);
        var vm = host.Get<RenameDialogViewModel>();
        vm.SampleFileName = "IMG_0042.jpg";
        vm.Template = "Gezi {n:3}";
        Assert.True(vm.IsValid);
        Assert.Equal(example, vm.ExampleText);

        vm.Template = "Gezi {nope}";
        Assert.False(vm.IsValid);
        Assert.StartsWith(error, vm.ValidationText, StringComparison.Ordinal);
        vm.Template = "a/b";
        Assert.False(vm.IsValid);
        vm.Template = "{name}";
        vm.CaseIndex = (int)NameCase.Upper;
        vm.KeepBoth = true;
        Assert.True(vm.IsValid);
        var spec = vm.BuildSpec();
        Assert.Equal(NameCase.Upper, spec.Case);
        Assert.Equal(ConflictPolicy.KeepBoth, vm.Policy);
        Assert.True(spec.KeepRelatedTogether); // on by default

        await vm.LoadPresetsAsync();
        Assert.Equal(WorkflowTemplates.BuiltIn.Count, vm.Presets.Count);
        vm.Apply(vm.Presets[2].Preset);  // "Lower-case names"
        Assert.Equal((int)NameCase.Lower, vm.CaseIndex);
        Assert.True(await vm.SaveAsPresetAsync("Benim kuralım"));
        Assert.Equal(WorkflowTemplates.BuiltIn.Count + 1, vm.Presets.Count);
        Assert.Contains(vm.Presets, p => p.Name == "Benim kuralım" && p.CanDelete);
    }

    [Fact]
    public async Task The_power_tools_switch_persists_and_an_invalid_import_is_refused_with_a_reason()
    {
        using var host = await PresentationHost.CreateAsync();
        var vm = host.Get<SettingsViewModel>().PowerTools;
        Assert.False(vm.IsEnabled); // off by default
        vm.IsEnabled = true;
        for (var i = 0; i < 300 && !host.Get<ISettingsService>().Current.AdvancedFeaturesEnabled; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(host.Get<ISettingsService>().Current.AdvancedFeaturesEnabled);
        Assert.True(host.Get<LibraryViewModel>().ShowPowerTools);

        await vm.ImportAsync("""{ "format": "archivex.workflows", "version": 1, "presets": [], "script": "calc.exe" }""");
        Assert.Equal("Nothing was imported: The file contains something that is not part of the presets format.", vm.Message);
        await vm.ImportAsync("""{ "format": "archivex.workflows", "version": 7, "presets": [] }""");
        Assert.Equal("Nothing was imported: The file was made for another version of the presets format.", vm.Message);
        await vm.LoadAsync();
        Assert.Equal(WorkflowTemplates.BuiltIn.Count, vm.Presets.Count);
        Assert.All(vm.Presets, p => Assert.False(p.CanDelete)); // built-in templates cannot be deleted

        var json = await vm.ExportAsync();
        Assert.Contains("archivex.workflows", json, StringComparison.Ordinal);
    }
}
