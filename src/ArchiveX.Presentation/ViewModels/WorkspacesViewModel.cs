using System.Collections.ObjectModel;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.Application.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Phase 20 completion (ADR-169): how the main window is arranged — the page it opens on and the sections it hides. With power tools off,
/// or with no workspace in use, this is always <see cref="Default"/>, so the window looks exactly as it did before workspaces existed.
/// </summary>
public sealed record WorkspaceLayout(Guid? WorkspaceId, string StartPage, IReadOnlySet<string> HiddenSections)
{
    public static WorkspaceLayout Default { get; } = new(null, NavigationKeys.Dashboard, new HashSet<string>(StringComparer.Ordinal));

    public static WorkspaceLayout Resolve(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.AdvancedFeaturesEnabled || WorkspaceRules.Active(settings) is not { } workspace)
        {
            return Default;
        }

        var known = NavigationKeys.PaneOrder.ToHashSet(StringComparer.Ordinal);
        var hidden = workspace.HiddenSections
            .Where(k => known.Contains(k) && !NavigationKeys.IsAlwaysShown(k))
            .ToHashSet(StringComparer.Ordinal);
        var start = known.Contains(workspace.StartPage) && !hidden.Contains(workspace.StartPage) ? workspace.StartPage : NavigationKeys.Dashboard;
        return new WorkspaceLayout(workspace.Id, start, hidden);
    }

    public bool IsHidden(string key) => HiddenSections.Contains(key);
}

/// <summary>A section of the pane as the workspace editor shows it.</summary>
public sealed partial class WorkspaceSectionOption : ObservableObject
{
    public WorkspaceSectionOption(string key, string label)
    {
        Key = key;
        Label = label;
    }

    public string Key { get; }

    public string Label { get; }

    [ObservableProperty]
    public partial bool IsHidden { get; set; }
}

/// <summary>A saved workspace in the Settings list.</summary>
public sealed record WorkspaceRow(Guid Id, string Name, string Summary, bool IsActive, string AutomationName, string ApplyName, string DeleteName)
{
    public bool CanApply => !IsActive;
}

/// <summary>
/// Settings → Power tools → Workspaces: save the current choice of start page, hidden sections and library layout under a name, switch
/// between workspaces, go back to the standard arrangement and delete. Only offered with power tools on. A workspace never hides data or
/// changes what a command does; every section stays reachable from Settings by switching back to the standard arrangement.
/// </summary>
public sealed partial class WorkspacesViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly ILocalizer _l;
    private readonly IAnnouncer _announcer;
    private readonly ILogger<WorkspacesViewModel> _logger;

    public WorkspacesViewModel(ISettingsService settings, ILocalizer localizer, IAnnouncer announcer, ILogger<WorkspacesViewModel> logger)
    {
        _settings = settings;
        _l = localizer;
        _announcer = announcer;
        _logger = logger;
        StartPages = [.. NavigationKeys.PaneOrder.Select(k => new WorkspaceSectionOption(k, SectionName(k)))];
        Sections = [.. NavigationKeys.PaneOrder.Where(k => !NavigationKeys.IsAlwaysShown(k)).Select(k => new WorkspaceSectionOption(k, SectionName(k)))];
        LayoutChoices = [_l.GetString("Workspace_LayoutKeep"), _l.GetString("Workspace_LayoutList"), _l.GetString("Workspace_LayoutGrid")];
        Load();
    }

    public ObservableCollection<WorkspaceRow> Workspaces { get; } = [];

    public bool HasWorkspaces => Workspaces.Count > 0;

    /// <summary>Pages a workspace can open on (every pane section).</summary>
    public IReadOnlyList<WorkspaceSectionOption> StartPages { get; }

    /// <summary>Sections a workspace can hide (all but the Dashboard; Settings is not in the list).</summary>
    public IReadOnlyList<WorkspaceSectionOption> Sections { get; }

    /// <summary>Keep the current layout, list, grid (indexes 0, 1, 2).</summary>
    public IReadOnlyList<string> LayoutChoices { get; }

    public static int MaxNameLength => WorkspaceDefinition.MaxNameLength;

    public bool CanAddWorkspace => Workspaces.Count < WorkspaceRules.MaxWorkspaces;

    public string ActiveName => Workspaces.FirstOrDefault(w => w.IsActive)?.Name ?? _l.GetString("Workspace_Standard");

    public string ActiveText => _l.Format("Workspace_InUse", ActiveName);

    public bool IsWorkspaceActive => Workspaces.Any(w => w.IsActive);

    [ObservableProperty]
    public partial string NewName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int NewStartPageIndex { get; set; }

    [ObservableProperty]
    public partial int NewLayoutIndex { get; set; }

    /// <summary>Why the editor's choice cannot be saved yet, or empty.</summary>
    [ObservableProperty]
    public partial string Validation { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasMessage { get; set; }

    [ObservableProperty]
    public partial string Message { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoticeSeverity MessageSeverity { get; set; }

    public void Load()
    {
        var settings = _settings.Current;
        Workspaces.Clear();
        foreach (var w in settings.Workspaces)
        {
            var active = w.Id == settings.ActiveWorkspaceId;
            var summary = Describe(w);
            Workspaces.Add(new WorkspaceRow(w.Id, w.Name, summary, active,
                active ? _l.Format("Workspace_RowActive", w.Name, summary) : w.Name + ", " + summary,
                _l.Format("Workspace_ApplyNamed", w.Name), _l.Format("Workspace_DeleteNamed", w.Name)));
        }

        OnPropertyChanged(nameof(HasWorkspaces));
        OnPropertyChanged(nameof(CanAddWorkspace));
        OnPropertyChanged(nameof(ActiveName));
        OnPropertyChanged(nameof(ActiveText));
        OnPropertyChanged(nameof(IsWorkspaceActive));
    }

    /// <summary>Fills the editor with the arrangement in use, so "save" keeps what the user sees now unless they change it.</summary>
    public void ResetEditor()
    {
        var layout = WorkspaceLayout.Resolve(_settings.Current);
        NewName = string.Empty;
        NewStartPageIndex = Math.Max(0, IndexOf(StartPages, layout.StartPage));
        NewLayoutIndex = 0;
        foreach (var s in Sections)
        {
            s.IsHidden = layout.IsHidden(s.Key);
        }

        Validation = string.Empty;
    }

    /// <summary>Checks the editor's choice; true when it can be saved. Sets <see cref="Validation"/>.</summary>
    public bool Validate()
    {
        var start = StartPages.ElementAtOrDefault(NewStartPageIndex)?.Key;
        Validation =
            !CanAddWorkspace ? _l.Format("Workspace_TooMany", WorkspaceRules.MaxWorkspaces)
            : !WorkspaceRules.IsUsableName(NewName, _settings.Current.Workspaces) ? _l.GetString(string.IsNullOrWhiteSpace(NewName) ? "Workspace_NameMissing" : "Workspace_NameUnusable")
            : start is null ? _l.GetString("Workspace_StartMissing")
            : Sections.Any(s => s.IsHidden && s.Key == start) ? _l.GetString("Workspace_StartHidden")
            : string.Empty;
        return Validation.Length == 0;
    }

    /// <summary>Saves the editor's choice as a new workspace (it is not switched to). False when invalid or not saved.</summary>
    public async Task<bool> SaveAsync()
    {
        if (!Validate())
        {
            return false;
        }

        var workspace = new WorkspaceDefinition
        {
            Id = Guid.NewGuid(),
            Name = NewName.Trim(),
            StartPage = StartPages[NewStartPageIndex].Key,
            HiddenSections = [.. Sections.Where(s => s.IsHidden).Select(s => s.Key)],
            LibraryLayout = NewLayoutIndex switch { 1 => LibraryLayout.List, 2 => LibraryLayout.Grid, _ => null },
        };

        try
        {
            await _settings.UpdateAsync(s => WorkspaceRules.Normalize(s with { Workspaces = [.. s.Workspaces, workspace] }));
            Show(NoticeSeverity.Success, _l.Format("Workspace_Saved", workspace.Name));
            Load();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Saving a workspace failed");
            Validation = ErrorText.Describe(ex, _l);
            return false;
        }
    }

    /// <summary>Switches to <paramref name="row"/>, or back to the standard arrangement when it is null. The shell follows the settings change.</summary>
    public async Task ApplyAsync(WorkspaceRow? row)
    {
        try
        {
            await _settings.UpdateAsync(s =>
            {
                var target = row is null ? null : s.Workspaces.FirstOrDefault(w => w.Id == row.Id);
                return target is null
                    ? s with { ActiveWorkspaceId = null }
                    : s with { ActiveWorkspaceId = target.Id, LibraryLayout = target.LibraryLayout ?? s.LibraryLayout };
            });
            Load();
            var text = _l.Format("Workspace_Switched", ActiveName);
            _announcer.Announce(text, AnnouncementKind.Status, "workspace");
            Show(NoticeSeverity.Informational, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Switching workspace failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    public async Task DeleteAsync(WorkspaceRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        try
        {
            await _settings.UpdateAsync(s => WorkspaceRules.Normalize(s with { Workspaces = [.. s.Workspaces.Where(w => w.Id != row.Id)] }));
            Show(NoticeSeverity.Informational, _l.Format("Workspace_Deleted", row.Name));
            Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Deleting a workspace failed");
            Show(NoticeSeverity.Error, ErrorText.Describe(ex, _l));
        }
    }

    private string Describe(WorkspaceDefinition w)
    {
        var start = SectionName(NavigationKeys.PaneOrder.Contains(w.StartPage) ? w.StartPage : NavigationKeys.Dashboard);
        var hidden = w.HiddenSections.Count(k => NavigationKeys.PaneOrder.Contains(k) && !NavigationKeys.IsAlwaysShown(k));
        return _l.Format("Workspace_Summary", start, hidden);
    }

    private string SectionName(string key) => _l.GetString($"Nav_{key}/Content");

    private static int IndexOf(IReadOnlyList<WorkspaceSectionOption> options, string key)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].Key == key)
            {
                return i;
            }
        }

        return -1;
    }

    private void Show(NoticeSeverity severity, string text)
    {
        MessageSeverity = severity;
        Message = text;
        HasMessage = true;
    }
}
