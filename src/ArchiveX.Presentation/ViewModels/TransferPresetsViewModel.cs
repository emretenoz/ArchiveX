using System.Collections.ObjectModel;
using ArchiveX.App.Services;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>Where a copy or move goes: a folder and the conflict choice. Nothing runs from it; the planner still previews.</summary>
public sealed record TransferDestination(string Folder, ConflictPolicy Policy);

/// <summary>
/// Phase 20 completion (ADR-167): the copy and move dialogs offer the user's copy or move presets, and the folder the user picks can be
/// saved as a new preset. Only shown with power tools on; with them off, the copy and move commands go straight to the folder picker as
/// before. A preset only fills in the destination: the operation is still planned, previewed and approved.
/// </summary>
public sealed partial class TransferPresetsViewModel : ObservableObject
{
    private readonly WorkflowPresetService _presets;
    private readonly ILocalizer _l;
    private readonly ILogger<TransferPresetsViewModel> _logger;

    public TransferPresetsViewModel(WorkflowPresetService presets, ILocalizer localizer, ILogger<TransferPresetsViewModel> logger)
    {
        _presets = presets;
        _l = localizer;
        _logger = logger;
    }

    /// <summary>Copy or Move (set by <see cref="LoadAsync"/>).</summary>
    public FileOperationKind Kind { get; private set; } = FileOperationKind.Copy;

    /// <summary>The user's presets of this kind that have a destination folder.</summary>
    public ObservableCollection<PresetRow> Presets { get; } = [];

    public bool HasPresets => Presets.Count > 0;

    public string Title => _l.GetString(Kind == FileOperationKind.Move ? "TransferPreset_MoveTitle" : "TransferPreset_CopyTitle");

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    public static PresetKind PresetKindFor(FileOperationKind kind) => kind switch
    {
        FileOperationKind.Copy => PresetKind.Copy,
        FileOperationKind.Move => PresetKind.Move,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only copy and move have destination presets."),
    };

    public async Task LoadAsync(FileOperationKind kind)
    {
        var presetKind = PresetKindFor(kind);
        Kind = kind;
        Presets.Clear();
        Message = string.Empty;
        try
        {
            foreach (var p in await _presets.ListAsync())
            {
                if (p.Kind == presetKind && !string.IsNullOrEmpty(p.Destination))
                {
                    Presets.Add(PowerToolsText.Row(p, _l));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Presets could not be loaded");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }

        OnPropertyChanged(nameof(HasPresets));
        OnPropertyChanged(nameof(Title));
    }

    /// <summary>The destination a preset fills in, or null (with a message) when it does not fit this command.</summary>
    public TransferDestination? Use(PresetRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var p = row.Preset;
        if (p.Kind != PresetKindFor(Kind) || string.IsNullOrEmpty(p.Destination))
        {
            Show(NoticeSeverity.Error, _l.GetString("TransferPreset_WrongKind"));
            return null;
        }

        return new TransferDestination(p.Destination, p.Policy);
    }

    /// <summary>Saves a picked folder as a preset of this kind. A blank name saves nothing and is not an error.</summary>
    public async Task<bool> SaveAsync(string? name, string folder, ConflictPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        try
        {
            await _presets.AddAsync(name, PresetKindFor(Kind), null, folder, policy);
            Show(NoticeSeverity.Success, _l.Format("TransferPreset_Saved", name.Trim()));
            return true;
        }
        catch (WorkflowConfigurationException ex)
        {
            Show(NoticeSeverity.Error, _l.Format("TransferPreset_NotSaved", PowerToolsText.Problem(ex.Problem, _l)));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Saving a preset failed");
            Show(NoticeSeverity.Error, _l.Format("TransferPreset_NotSaved", ErrorText.Describe(ex, _l)));
            return false;
        }
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
    }
}
