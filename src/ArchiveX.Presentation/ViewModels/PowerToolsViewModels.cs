using System.Collections.ObjectModel;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Workflows;
using ArchiveX.Domain.FileOperations;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

// Phase 20 (ADR-151 … ADR-154): the UI side of the rename engine and of presets. Nothing here changes a file: the rename dialog only
// builds naming rules; planning, preview and approval are the Phase 19 flow (FileOperationLauncher, FileOperationDialogs).

/// <summary>One preset in a list (built-in templates are marked and cannot be deleted).</summary>
public sealed record PresetRow(OperationPreset Preset, string Name, string Description, bool CanDelete, string DeleteName)
{
    public string AutomationName => Name + ", " + Description;
}

/// <summary>
/// The bulk-rename dialog: naming template, find/replace, letter case, counter, order, related files, conflict choice and presets.
/// The template is checked as it is typed; an example shows the result for the first selected file. Case conversion uses the UI
/// language (Turkish İ/ı), recorded in the plan so the preview and the result agree.
/// </summary>
public sealed partial class RenameDialogViewModel : ObservableObject
{
    private readonly WorkflowPresetService _presets;
    private readonly ILocalizer _l;
    private readonly ILogger<RenameDialogViewModel> _logger;

    public RenameDialogViewModel(WorkflowPresetService presets, ILocalizer localizer, ILogger<RenameDialogViewModel> logger)
    {
        _presets = presets;
        _l = localizer;
        _logger = logger;
        Validate();
    }

    public ObservableCollection<PresetRow> Presets { get; } = [];

    /// <summary>Name of the first selected file, for the example (set by the page).</summary>
    public string SampleFileName { get; set; } = string.Empty;

    public DateTimeOffset? SampleModifiedUtc { get; set; }

    public string TokenHelp => _l.Format("Rename_TokenHelp"); // literal {tokens}, written {{ }} in the resources

    [ObservableProperty]
    public partial string Template { get; set; } = "{name}";

    [ObservableProperty]
    public partial string Find { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Replace { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool MatchCase { get; set; }

    /// <summary>Index into <see cref="NameCase"/> (Keep, Lower, Upper, Title).</summary>
    [ObservableProperty]
    public partial int CaseIndex { get; set; }

    /// <summary>Index into <see cref="ExtensionCase"/> (Keep, Lower, Upper).</summary>
    [ObservableProperty]
    public partial int ExtensionCaseIndex { get; set; }

    /// <summary>Index into <see cref="RenameOrder"/> (Name, Modified, Taken).</summary>
    [ObservableProperty]
    public partial int OrderIndex { get; set; }

    [ObservableProperty]
    public partial double CounterStart { get; set; } = 1;

    [ObservableProperty]
    public partial bool KeepRelatedTogether { get; set; } = true;

    /// <summary>Conflicts: off = skip the file (default), on = "name (2).ext". Replacing is never offered.</summary>
    [ObservableProperty]
    public partial bool KeepBoth { get; set; }

    [ObservableProperty]
    public partial bool IsValid { get; set; }

    [ObservableProperty]
    public partial string ValidationText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ExampleText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PresetMessage { get; set; } = string.Empty;

    partial void OnTemplateChanged(string value) => Validate();

    partial void OnFindChanged(string value) => Validate();

    partial void OnReplaceChanged(string value) => Validate();

    partial void OnMatchCaseChanged(bool value) => Validate();

    partial void OnCaseIndexChanged(int value) => Validate();

    partial void OnExtensionCaseIndexChanged(int value) => Validate();

    partial void OnCounterStartChanged(double value) => Validate();

    public ConflictPolicy Policy => KeepBoth ? ConflictPolicy.KeepBoth : ConflictPolicy.Skip;

    /// <summary>The naming rules as entered. Only call when <see cref="IsValid"/>.</summary>
    public RenameSpec BuildSpec() => new()
    {
        Template = Template,
        Find = string.IsNullOrEmpty(Find) ? null : Find,
        Replace = Replace ?? string.Empty,
        MatchCase = MatchCase,
        Case = Enum.IsDefined((NameCase)CaseIndex) ? (NameCase)CaseIndex : NameCase.Keep,
        ExtensionCase = Enum.IsDefined((ExtensionCase)ExtensionCaseIndex) ? (ExtensionCase)ExtensionCaseIndex : ExtensionCase.Keep,
        Order = Enum.IsDefined((RenameOrder)OrderIndex) ? (RenameOrder)OrderIndex : RenameOrder.Name,
        CounterStart = double.IsFinite(CounterStart) ? (int)Math.Clamp(CounterStart, 0, RenameSpec.MaxCounter) : 1,
        KeepRelatedTogether = KeepRelatedTogether,
        CultureName = CultureInfo.CurrentUICulture.Name.Length > 0 ? CultureInfo.CurrentUICulture.Name : null,
    };

    public async Task LoadPresetsAsync()
    {
        Presets.Clear();
        try
        {
            foreach (var p in (await _presets.ListAsync()).Where(p => p.Kind == PresetKind.Rename))
            {
                Presets.Add(PowerToolsText.Row(p, _l));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Presets could not be loaded");
        }
    }

    /// <summary>Fills the dialog from a preset. Nothing runs: the user still previews and approves.</summary>
    public void Apply(OperationPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (preset.Rename is not { } r)
        {
            return;
        }

        Template = r.Template;
        Find = r.Find ?? string.Empty;
        Replace = r.Replace;
        MatchCase = r.MatchCase;
        CaseIndex = (int)r.Case;
        ExtensionCaseIndex = (int)r.ExtensionCase;
        OrderIndex = (int)r.Order;
        CounterStart = r.CounterStart;
        KeepRelatedTogether = r.KeepRelatedTogether;
        KeepBoth = preset.Policy == ConflictPolicy.KeepBoth;
        PresetMessage = _l.Format("Rename_PresetApplied", PowerToolsText.Row(preset, _l).Name);
    }

    public async Task<bool> SaveAsPresetAsync(string name)
    {
        if (!IsValid)
        {
            return false;
        }

        try
        {
            await _presets.AddAsync(name, PresetKind.Rename, BuildSpec() with { CultureName = null }, null, Policy);
            PresetMessage = _l.Format("Rename_PresetSaved", name.Trim());
            await LoadPresetsAsync();
            return true;
        }
        catch (WorkflowConfigurationException ex)
        {
            PresetMessage = PowerToolsText.Problem(ex.Problem, _l);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Saving a preset failed");
            PresetMessage = ErrorText.Describe(ex, _l);
            return false;
        }
    }

    private void Validate()
    {
        try
        {
            var spec = BuildSpec();
            RenameTemplate.ValidateSpec(spec);
            var template = RenameTemplate.Parse(spec.Template);
            var sample = SampleFileName.Length > 0 ? SampleFileName : "IMG_0001.jpg";
            var example = template.Apply(spec, new RenameInput(sample, _l.GetString("Rename_ExampleFolder"), SampleModifiedUtc ?? DateTimeOffset.Now,
                new DateTime(2025, 7, 14, 18, 30, 0), 4000, 3000, spec.CounterStart));
            ExampleText = example is null ? string.Empty : _l.Format("Rename_Example", sample, example);
            ValidationText = string.Empty;
            IsValid = true;
        }
        catch (RenameTemplateException ex)
        {
            ValidationText = FileOperationText.Template(ex.Problem, _l);
            ExampleText = string.Empty;
            IsValid = false;
        }
    }
}

/// <summary>Settings → Power tools: the switch for advanced features and the user's presets (import, export, delete).</summary>
public sealed partial class PowerToolsSettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly WorkflowPresetService _presets;
    private readonly ILocalizer _l;
    private readonly IAnnouncer _announcer;
    private readonly ILogger<PowerToolsSettingsViewModel> _logger;
    private readonly bool _initialized;

    public PowerToolsSettingsViewModel(ISettingsService settings, WorkflowPresetService presets, ILocalizer localizer, IAnnouncer announcer,
        ILogger<PowerToolsSettingsViewModel> logger)
    {
        _settings = settings;
        _presets = presets;
        _l = localizer;
        _announcer = announcer;
        _logger = logger;
        IsEnabled = settings.Current.AdvancedFeaturesEnabled;
        _initialized = true;
    }

    public ObservableCollection<PresetRow> Presets { get; } = [];

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_initialized)
        {
            _ = SaveAsync(value);
        }
    }

    private async Task SaveAsync(bool value)
    {
        try
        {
            await _settings.UpdateAsync(s => s with { AdvancedFeaturesEnabled = value });
            _announcer.Announce(_l.GetString(value ? "PowerTools_Enabled" : "PowerTools_Disabled"), AnnouncementKind.Status, "power-tools");
            if (value)
            {
                await LoadAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Saving the advanced-features setting failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public async Task LoadAsync()
    {
        Presets.Clear();
        try
        {
            foreach (var p in await _presets.ListAsync())
            {
                Presets.Add(PowerToolsText.Row(p, _l));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public async Task DeleteAsync(PresetRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.CanDelete)
        {
            return;
        }

        try
        {
            if (await _presets.DeleteAsync(row.Preset.Id))
            {
                Show(NoticeSeverity.Informational, _l.Format("PowerTools_Deleted", row.Name));
            }

            await LoadAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    /// <summary>Imports a document the user picked. The whole document is validated first; an invalid one changes nothing.</summary>
    public async Task ImportAsync(string json)
    {
        try
        {
            var added = await _presets.ImportAsync(json);
            Show(NoticeSeverity.Success, _l.Format("PowerTools_Imported", added.ToString("N0", CultureInfo.CurrentCulture)));
            await LoadAsync();
        }
        catch (WorkflowConfigurationException ex)
        {
            Show(NoticeSeverity.Error, _l.Format("PowerTools_ImportRefused", PowerToolsText.Problem(ex.Problem, _l)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public async Task<string?> ExportAsync()
    {
        try
        {
            return await _presets.ExportAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
            return null;
        }
    }

    public void ReportExported(string path) => Show(NoticeSeverity.Success, _l.Format("PowerTools_Exported", path));

    public void ReportError(string message) => Show(NoticeSeverity.Error, message);

    private void Show(NoticeSeverity severity, string message)
    {
        MessageSeverity = severity;
        Message = message;
        HasMessage = true;
        _announcer.Announce(message, severity == NoticeSeverity.Error ? AnnouncementKind.Important : AnnouncementKind.Status, "power-tools");
    }
}

/// <summary>Localized texts of Phase 20 values (each enum value has a resource; LocalizationResourceTests checks parity).</summary>
public static class PowerToolsText
{
    public static string Problem(WorkflowProblem problem, ILocalizer l) => l.GetString("Workflow_Problem_" + problem);

    public static PresetRow Row(OperationPreset p, ILocalizer l)
    {
        // Built-in templates have resource names; the user's presets show the name they gave.
        var name = p.BuiltIn ? l.GetString("Preset_BuiltIn_" + p.Id.ToString("N")[^1..]) : p.Name;
        var description = p.Kind == PresetKind.Workflow
            ? l.Format("Preset_Describe_Workflow", string.Join(" → ", (p.Steps ?? []).Select(s => Describe(s.Kind, s.Rename, s.Destination, l))))
            : Describe(p.Kind, p.Rename, p.Destination, l);
        if (p.BuiltIn)
        {
            description += " " + l.GetString("Preset_BuiltInSuffix");
        }

        return new PresetRow(p, name, description, !p.BuiltIn, l.Format("PowerTools_DeletePreset", name));
    }

    private static string Describe(PresetKind kind, RenameSpec? rename, string? destination, ILocalizer l) => kind switch
    {
        PresetKind.Rename => l.Format("Preset_Describe_Rename", rename?.Template ?? string.Empty),
        PresetKind.Copy => l.Format("Preset_Describe_Copy", destination ?? "—"),
        _ => l.Format("Preset_Describe_Move", destination ?? "—"),
    };
}
