using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadVaultAsync();
        await ViewModel.LoadCacheUsageAsync();
        await ViewModel.ContentIndex.LoadAsync();
        await ViewModel.MediaAnalysis.LoadAsync();
        await ViewModel.PowerTools.LoadAsync();
        ViewModel.Workspaces.Load();
    }

    // ------------------------------------------------------------------ Phase 20: presets (logic in PowerToolsSettingsViewModel)

    private async void OnDeletePresetClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PresetRow row)
        {
            await ViewModel.PowerTools.DeleteAsync(row);
        }
    }

    /// <summary>Phase 20 completion (ADR-168): builds a workflow from the user's presets. Nothing runs from Settings.</summary>
    private async void OnNewWorkflowClick(object sender, RoutedEventArgs e)
    {
        if (Dialogs.IsOpen)
        {
            return;
        }

        var workflows = App.Services.GetRequiredService<WorkflowsViewModel>();
        await workflows.LoadAsync();
        if (await FileOperationDialogs.ShowWorkflowBuilderAsync(XamlRoot, App.Services.GetRequiredService<ILocalizer>(), workflows))
        {
            await ViewModel.PowerTools.LoadAsync();
        }
    }

    // ------------------------------------------------------------------ Phase 20 completion (ADR-169): workspaces (logic in WorkspacesViewModel)

    private async void OnNewWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if (Dialogs.IsOpen)
        {
            return;
        }

        ViewModel.Workspaces.ResetEditor();
        await FileOperationDialogs.ShowWorkspaceEditorAsync(XamlRoot, App.Services.GetRequiredService<ILocalizer>(), ViewModel.Workspaces);
    }

    private async void OnApplyWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is WorkspaceRow row)
        {
            await ViewModel.Workspaces.ApplyAsync(row);
        }
    }

    private async void OnStandardWorkspaceClick(object sender, RoutedEventArgs e) => await ViewModel.Workspaces.ApplyAsync(null);

    private async void OnDeleteWorkspaceClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is WorkspaceRow row)
        {
            await ViewModel.Workspaces.DeleteAsync(row);
        }
    }

    private async void OnImportPresetsClick(object sender, RoutedEventArgs e)
    {
        var window = App.Services.GetRequiredService<WindowContext>();
        var l = App.Services.GetRequiredService<ILocalizer>();
        try
        {
            if (await window.PickOpenFileAsync(".json") is not { } path)
            {
                return;
            }

            if (new FileInfo(path).Length > ArchiveX.Application.Workflows.WorkflowConfiguration.MaxBytes)
            {
                ViewModel.PowerTools.ReportError(l.Format("PowerTools_ImportRefused", l.GetString("Workflow_Problem_TooLarge"))); // not read at all
                return;
            }

            await ViewModel.PowerTools.ImportAsync(await File.ReadAllTextAsync(path));
        }
        catch (Exception ex) when (ex is PickerUnavailableException or IOException or UnauthorizedAccessException)
        {
            ViewModel.PowerTools.ReportError(ErrorText.Describe(ex, l));
        }
    }

    private async void OnExportPresetsClick(object sender, RoutedEventArgs e)
    {
        var window = App.Services.GetRequiredService<WindowContext>();
        var l = App.Services.GetRequiredService<ILocalizer>();
        try
        {
            if (await ViewModel.PowerTools.ExportAsync() is not { } json
                || await window.PickSaveFileAsync("archivex-presets", l.GetString("Preset_FileType"), ".json") is not { } path)
            {
                return;
            }

            await File.WriteAllTextAsync(path, json);
            ViewModel.PowerTools.ReportExported(path);
        }
        catch (Exception ex) when (ex is PickerUnavailableException or IOException or UnauthorizedAccessException)
        {
            ViewModel.PowerTools.ReportError(ErrorText.Describe(ex, l));
        }
    }

    private async void OnAnalyzeMediaClick(object sender, RoutedEventArgs e) => await ViewModel.MediaAnalysis.AnalyzeNowAsync(everything: false);

    private async void OnReanalyzeMediaClick(object sender, RoutedEventArgs e) => await ViewModel.MediaAnalysis.AnalyzeNowAsync(everything: true);

    private async void OnRefreshMediaClick(object sender, RoutedEventArgs e) => await ViewModel.MediaAnalysis.LoadAsync();

    private async void OnClearMediaClick(object sender, RoutedEventArgs e)
    {
        var l = App.Services.GetRequiredService<ILocalizer>();
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, l, l.GetString("Media_ClearTitle"), l.GetString("Media_ClearText"), l.GetString("Media_ClearConfirm")))
        {
            await ViewModel.MediaAnalysis.ClearAsync();
        }
    }

    private async void OnClearCacheClick(object sender, RoutedEventArgs e) => await ViewModel.ClearCacheAsync();

    private async void OnIndexNowClick(object sender, RoutedEventArgs e) => await ViewModel.ContentIndex.IndexNowAsync();

    private async void OnRefreshContentClick(object sender, RoutedEventArgs e) => await ViewModel.ContentIndex.LoadAsync();

    private async void OnClearContentClick(object sender, RoutedEventArgs e)
    {
        var l = App.Services.GetRequiredService<ILocalizer>();
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, l, l.GetString("ContentIndex_ClearTitle"), l.GetString("ContentIndex_ClearText"), l.GetString("ContentIndex_ClearConfirm")))
        {
            await ViewModel.ContentIndex.ClearAsync();
        }
    }

    private async void OnChangeVaultClick(object sender, RoutedEventArgs e)
    {
        string? folder;
        try
        {
            folder = await App.Services.GetRequiredService<WindowContext>().PickFolderAsync();
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportVaultError(App.Services.GetRequiredService<ILocalizer>().Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (folder is not null)
        {
            await ViewModel.ChangeVaultAsync(folder);
        }
    }
}
