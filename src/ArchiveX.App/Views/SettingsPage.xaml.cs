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
    }

    private async void OnClearCacheClick(object sender, RoutedEventArgs e) => await ViewModel.ClearCacheAsync();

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
