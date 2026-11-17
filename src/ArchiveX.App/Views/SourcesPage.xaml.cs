using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class SourcesPage : Page
{
    private readonly WindowContext _window;
    private readonly ILocalizer _localizer;

    public SourcesPage()
    {
        ViewModel = App.Services.GetRequiredService<SourcesViewModel>();
        _window = App.Services.GetRequiredService<WindowContext>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public SourcesViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        string? folder;
        try
        {
            folder = await _window.PickFolderAsync();
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportError(_localizer.Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (folder is not null)
        {
            await ViewModel.AddFolderAsync(folder);
        }
    }

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await ViewModel.RescanSelectedAsync();

    private void OnCancelScanClick(object sender, RoutedEventArgs e) => ViewModel.CancelScan();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.Selected = SourcesList.SelectedItem as SourceRow;

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } selected)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _localizer.GetString("Sources_RemoveConfirmTitle"),
            Content = _localizer.Format("Sources_RemoveConfirmText", selected.Name, selected.RootPath),
            PrimaryButtonText = _localizer.GetString("Sources_RemoveConfirmButton"),
            CloseButtonText = _localizer.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.RemoveSelectedAsync();
        }
    }
}
