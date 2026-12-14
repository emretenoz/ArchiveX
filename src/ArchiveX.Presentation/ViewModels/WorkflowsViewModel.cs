using System.Collections.ObjectModel;
using ArchiveX.App.Services;
using ArchiveX.Application.Workflows;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Phase 20 completion (ADR-168), power tools only: the user's workflows (to run on the selected items) and the workflow builder. A
/// workflow is made from presets the user already has: each step copies the values of a rename preset, or of a copy or move preset
/// with a folder. Two to four steps; a copy can only be the last one. Building or saving a workflow runs nothing.
/// </summary>
public sealed partial class WorkflowsViewModel : ObservableObject
{
    private readonly WorkflowPresetService _presets;
    private readonly ILocalizer _l;
    private readonly ILogger<WorkflowsViewModel> _logger;

    public WorkflowsViewModel(WorkflowPresetService presets, ILocalizer localizer, ILogger<WorkflowsViewModel> logger)
    {
        _presets = presets;
        _l = localizer;
        _logger = logger;
        Validate();
    }

    /// <summary>The user's workflows, to run.</summary>
    public ObservableCollection<PresetRow> Workflows { get; } = [];

    /// <summary>Presets that can become a step: rename presets (built-in ones too), and copy or move presets that have a folder.</summary>
    public ObservableCollection<PresetRow> StepChoices { get; } = [];

    /// <summary>The steps of the workflow being built, in order.</summary>
    public ObservableCollection<PresetRow> Steps { get; } = [];

    public bool HasWorkflows => Workflows.Count > 0;

    [ObservableProperty]
    public partial bool IsValid { get; set; }

    [ObservableProperty]
    public partial string ValidationText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    public bool CanAddStep => Steps.Count < WorkflowConfiguration.MaxSteps;

    public async Task LoadAsync()
    {
        Workflows.Clear();
        StepChoices.Clear();
        try
        {
            foreach (var p in await _presets.ListAsync())
            {
                if (p.Kind == PresetKind.Workflow)
                {
                    Workflows.Add(PowerToolsText.Row(p, _l));
                }
                else if (p.Kind == PresetKind.Rename || !string.IsNullOrEmpty(p.Destination))
                {
                    StepChoices.Add(PowerToolsText.Row(p, _l));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Workflows could not be loaded");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }

        OnPropertyChanged(nameof(HasWorkflows));
    }

    public void AddStep(PresetRow choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        if (CanAddStep && choice.Preset.Kind != PresetKind.Workflow)
        {
            Steps.Add(choice);
        }

        Validate();
    }

    public void RemoveStep(int index)
    {
        if (index >= 0 && index < Steps.Count)
        {
            Steps.RemoveAt(index);
        }

        Validate();
    }

    public void MoveStepUp(int index)
    {
        if (index > 0 && index < Steps.Count)
        {
            Steps.Move(index, index - 1);
        }

        Validate();
    }

    /// <summary>The steps as stored: the values of each chosen preset at the time the workflow is saved.</summary>
    public IReadOnlyList<WorkflowStep> BuildSteps() =>
        [.. Steps.Select(r => new WorkflowStep { Kind = r.Preset.Kind, Rename = r.Preset.Rename, Destination = r.Preset.Destination, Policy = r.Preset.Policy })];

    public async Task<bool> SaveAsync(string? name)
    {
        if (!IsValid || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        try
        {
            await _presets.AddWorkflowAsync(name, BuildSteps());
            Show(NoticeSeverity.Success, _l.Format("Workflow_Saved", name.Trim()));
            Steps.Clear();
            Validate();
            await LoadAsync();
            return true;
        }
        catch (WorkflowConfigurationException ex)
        {
            Show(NoticeSeverity.Error, _l.Format("TransferPreset_NotSaved", PowerToolsText.Problem(ex.Problem, _l)));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Saving a workflow failed");
            Show(NoticeSeverity.Error, _l.Format("TransferPreset_NotSaved", ErrorText.Describe(ex, _l)));
            return false;
        }
    }

    private void Validate()
    {
        var copyIndex = Steps.Select((r, i) => (r, i)).FirstOrDefault(x => x.r.Preset.Kind == PresetKind.Copy, (null!, -1)).Item2;
        ValidationText = Steps.Count < WorkflowConfiguration.MinSteps ? _l.Format("Workflow_Builder_TooFew", WorkflowConfiguration.MinSteps)
            : Steps.Count > WorkflowConfiguration.MaxSteps ? _l.Format("Workflow_Builder_TooMany", WorkflowConfiguration.MaxSteps)
            : copyIndex >= 0 && copyIndex < Steps.Count - 1 ? _l.GetString("Workflow_Builder_CopyLast")
            : string.Empty;
        IsValid = ValidationText.Length == 0;
        OnPropertyChanged(nameof(CanAddStep));
    }

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
    }
}
