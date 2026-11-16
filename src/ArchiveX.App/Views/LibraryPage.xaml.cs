using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>All Files and Managed Archive (same page, different initial filter).</summary>
public sealed partial class LibraryPage : Page
{
    private readonly WindowContext _window;
    private readonly ILocalizer _localizer;

    public LibraryPage()
    {
        ViewModel = App.Services.GetRequiredService<LibraryViewModel>();
        _window = App.Services.GetRequiredService<WindowContext>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public LibraryViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var key = e.Parameter as string ?? NavigationCatalog.AllFiles;
        TitleText.Text = _localizer.GetString($"Nav_{key}/Content");
        await ViewModel.InitializeAsync(key == NavigationCatalog.Managed ? StoragePresence.Managed : StoragePresence.None);
    }

    private async void OnImportClick(object sender, RoutedEventArgs e) => await ImportAsync();

    private async void OnImportInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ImportAsync();
    }

    private async Task ImportAsync()
    {
        if (ViewModel.IsImporting)
        {
            return;
        }

        IReadOnlyList<string> files;
        try
        {
            files = await _window.PickFilesAsync();
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportError(_localizer.Format("Common_PickerFailed", ex.Message));
            return;
        }

        await ViewModel.ImportAsync(files);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.RefreshAsync();
    }

    private void OnCancelImportClick(object sender, RoutedEventArgs e) => ViewModel.CancelImport();

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await ViewModel.SelectAsync(ItemsList.SelectedItem as ItemRow);

    private async void OnCopyToVaultClick(object sender, RoutedEventArgs e) => await ViewModel.CopySelectedToVaultAsync();
}
