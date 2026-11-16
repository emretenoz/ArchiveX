using ArchiveX.App.Navigation;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class IntegrityPage : Page
{
    public IntegrityPage()
    {
        ViewModel = App.Services.GetRequiredService<IntegrityViewModel>();
        InitializeComponent();
    }

    public IntegrityViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Attach();
        await ViewModel.LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Detach();
        base.OnNavigatedFrom(e);
    }

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private async void OnQuickCheckClick(object sender, RoutedEventArgs e) => await ViewModel.CheckDatabaseAsync(DatabaseCheckLevel.Quick);

    private async void OnFullCheckClick(object sender, RoutedEventArgs e) => await ViewModel.CheckDatabaseAsync(DatabaseCheckLevel.Full);

    private async void OnVerifyClick(object sender, RoutedEventArgs e) => await ViewModel.VerifyStorageAsync();

    private async void OnRebuildClick(object sender, RoutedEventArgs e) => await ViewModel.RebuildIndexAsync();

    private void OnReviewFailuresClick(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(BackgroundTasksPage), NavigationCatalog.Tasks + ":Attention");

    private void OnInterruptedClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(RecoveryPage), NavigationCatalog.Recovery);

    private void OnExportClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(DiagnosticsPage), NavigationCatalog.Diagnostics);
}
