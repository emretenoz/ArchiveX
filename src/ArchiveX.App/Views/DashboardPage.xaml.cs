using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class DashboardPage : Page
{
    private readonly INavigationService _navigation;

    public DashboardPage()
    {
        // Frame navigation requires parameterless pages, so view models are resolved here.
        ViewModel = App.Services.GetRequiredService<DashboardViewModel>();
        _navigation = App.Services.GetRequiredService<INavigationService>();
        InitializeComponent();
    }

    public DashboardViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync(); // never throws: failures are shown in the page
    }

    private void OnOpenTasksClick(object sender, RoutedEventArgs e) => _navigation.Navigate(NavigationKeys.Tasks);

    private void OnOpenRecoveryClick(object sender, RoutedEventArgs e) => _navigation.Navigate(NavigationKeys.Recovery);

    private void OnOpenIntegrityClick(object sender, RoutedEventArgs e) => _navigation.Navigate(NavigationKeys.Integrity);

    private void OnStartImportClick(object sender, RoutedEventArgs e) => _navigation.Navigate(NavigationKeys.Managed);

    private void OnStartAddFolderClick(object sender, RoutedEventArgs e) => _navigation.Navigate(NavigationKeys.Referenced);

    private async void OnHideStartClick(object sender, RoutedEventArgs e) => await ViewModel.HideGettingStartedAsync();
}
