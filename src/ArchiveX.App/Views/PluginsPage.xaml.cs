using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>
/// Plugins (Phase 17). Pickers and dialogs live here; every consequential step is a separate, explicit decision: inspecting a package runs
/// nothing; installing shows what the package is and asks; enabling shows each permission in plain words and asks; removal asks whether
/// the plugin's own data goes too. The user's files are never part of any of these steps.
/// </summary>
public sealed partial class PluginsPage : Page
{
    private readonly ILocalizer _l;
    private readonly WindowContext _window;

    public PluginsPage()
    {
        ViewModel = App.Services.GetRequiredService<PluginsViewModel>();
        _l = App.Services.GetRequiredService<ILocalizer>();
        _window = App.Services.GetRequiredService<WindowContext>();
        InitializeComponent();
    }

    public PluginsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.Dispose();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => ViewModel.Cancel();

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();

    private ContentDialog Dialog(string title, UIElement content, string primary, bool consequential = false) => new()
    {
        XamlRoot = XamlRoot,
        Title = title,
        Content = new ScrollViewer { Content = content, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        PrimaryButtonText = primary,
        CloseButtonText = _l.GetString("Common_Cancel"),
        // Installing, enabling and removing are never the default: Enter means Cancel.
        DefaultButton = consequential ? ContentDialogButton.Close : ContentDialogButton.Primary,
    };

    // ------------------------------------------------------------------ install / update (inspect → preview → approve)
    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        string? path;
        try
        {
            var files = await _window.PickFilesAsync();
            path = files.Count > 0 ? files[0] : null;
        }
        catch (PickerUnavailableException ex)
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _l, _l.Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (path is null)
        {
            return;
        }

        await ViewModel.PreviewPackageAsync(path);
        if (ViewModel.PendingPreview is null)
        {
            return;
        }

        var panel = new StackPanel { Spacing = 6, MaxWidth = 520 };
        foreach (var line in ViewModel.PreviewLines)
        {
            panel.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        }

        if (!ViewModel.CanApprovePreview)
        {
            var refused = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = ViewModel.PreviewTitle,
                Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
                CloseButtonText = _l.GetString("Common_Ok"),
                DefaultButton = ContentDialogButton.Close,
            };
            await Dialogs.ShowAsync(refused);
            ViewModel.DiscardPreview();
            return;
        }

        var dialog = Dialog(ViewModel.PreviewTitle, panel, _l.GetString(ViewModel.PendingPreview.IsUpdate ? "Plugins_UpdatePrimary" : "Plugins_InstallPrimary"), consequential: true);
        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.ApprovePreviewAsync();
        }
        else
        {
            ViewModel.DiscardPreview();
        }
    }

    // ------------------------------------------------------------------ permissions (enable / change)
    private async void OnEnableClick(object sender, RoutedEventArgs e)
    {
        if (!await ViewModel.PreparePermissionChoicesAsync() || ViewModel.SelectedPlugin is not { } row)
        {
            return;
        }

        var panel = new StackPanel { Spacing = 12, MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = _l.Format("Plugins_PermissionDialogIntro", row.Title), TextWrapping = TextWrapping.Wrap });
        foreach (var choice in ViewModel.PermissionChoices)
        {
            // Phase 18: the spoken name is the visible label, including "(required)" (it was the title alone).
            var label = choice.Title + (choice.Required ? " (" + _l.GetString("Plugins_PermRequired") + ")" : string.Empty);
            var box = new CheckBox
            {
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = choice.IsChecked,
                IsEnabled = choice.CanToggle,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(box, choice.Description);
            box.Checked += (_, _) => choice.IsChecked = true;
            box.Unchecked += (_, _) => choice.IsChecked = false;
            var item = new StackPanel { Spacing = 2 };
            item.Children.Add(box);
            item.Children.Add(new TextBlock { Text = choice.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 0), Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MutedBodyStyle"] });
            panel.Children.Add(item);
        }

        panel.Children.Add(new TextBlock { Text = _l.GetString("Plugins_PermissionDialogIsolation"), TextWrapping = TextWrapping.Wrap });
        var primary = row.CanEnable ? "Plugins_EnablePrimary" : "Plugins_PermissionsPrimary";
        if (await Dialogs.ShowAsync(Dialog(_l.Format("Plugins_PermissionDialogTitle", row.Title), panel, _l.GetString(primary), consequential: true)) == ContentDialogResult.Primary)
        {
            await ViewModel.ApplyPermissionChoicesAsync();
        }
    }

    private async void OnDisableClick(object sender, RoutedEventArgs e) => await ViewModel.DisableAsync();

    // ------------------------------------------------------------------ removal
    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedPlugin is not { } row)
        {
            return;
        }

        var panel = new StackPanel { Spacing = 12, MaxWidth = 480 };
        panel.Children.Add(new TextBlock { Text = _l.Format("Plugins_RemoveText", row.Title), TextWrapping = TextWrapping.Wrap });
        var removeData = new CheckBox { Content = new TextBlock { Text = _l.GetString("Plugins_RemoveDataOption"), TextWrapping = TextWrapping.Wrap } };
        panel.Children.Add(removeData);
        if (await Dialogs.ShowAsync(Dialog(_l.GetString("Plugins_RemoveTitle"), panel, _l.GetString("Plugins_RemovePrimary"), consequential: true)) == ContentDialogResult.Primary)
        {
            await ViewModel.RemoveAsync(removeData.IsChecked == true);
        }
    }

    private async void OnDeleteDataClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedPlugin is { } row
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Plugins_DeleteDataTitle"), _l.Format("Plugins_DeleteDataText", row.Title), _l.GetString("Plugins_DeleteDataPrimary")))
        {
            await ViewModel.DeleteDataAsync();
        }
    }

    private async void OnRetryRemovalClick(object sender, RoutedEventArgs e) => await ViewModel.RetryRemovalAsync();

    // ------------------------------------------------------------------ extension points
    private async void OnClassifyClick(object sender, RoutedEventArgs e) => await ViewModel.ClassifyAsync();

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedPlugin is not { CanExport: true, ExportExtension: { } extension } row)
        {
            return;
        }

        string? path;
        try
        {
            // CHECK2-002: the picker's type label always shows the real extension, not only the plugin's own format name.
            var label = row.ExportFormat is { } format ? $"{format} (.{extension})" : "." + extension;
            path = await _window.PickSaveFileAsync(ViewModel.SuggestedExportName, label, "." + extension);
        }
        catch (PickerUnavailableException ex)
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _l, _l.Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (path is not null)
        {
            await ViewModel.ExportAsync(path);
        }
    }
}
