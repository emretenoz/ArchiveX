using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace ArchiveX.App.Views;

public sealed partial class DuplicatesPage : Page
{
    private readonly ILocalizer _localizer;

    public DuplicatesPage()
    {
        ViewModel = App.Services.GetRequiredService<DuplicatesViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public DuplicatesViewModel ViewModel { get; }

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

    private async void OnAnalyzeClick(object sender, RoutedEventArgs e) => await ViewModel.AnalyzeAsync();

    private async void OnMoreClick(object sender, RoutedEventArgs e) => await ViewModel.LoadMoreAsync();

    private async void OnCollectClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DuplicateGroupRow group)
        {
            return;
        }

        var name = await Dialogs.PromptTextAsync(XamlRoot, _localizer, _localizer.GetString("Duplicates_CollectTitle"),
            _localizer.GetString("Collections_NamePlaceholder"), _localizer.GetString("Common_Create"),
            _localizer.Format("Duplicates_CollectDefaultName", group.Hash[..8]));
        if (name is not null)
        {
            await ViewModel.CollectAsync(group, name);
        }
    }

    /// <summary>Phase 19: plan → preview → approve for the marked copies of one group (never the last copy; Recycle Bin only).</summary>
    private async void OnCleanUpClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DuplicateGroupRow group)
        {
            return;
        }

        var attempt = await ViewModel.PlanCleanUpAsync(group);
        if (await FileOperationDialogs.ReviewAndApproveAsync(XamlRoot, _localizer, ViewModel.Operations, attempt) is { } result)
        {
            await ViewModel.ReportAsync(result.Started, result.Message);
        }
    }

    private void OnCopyPathsClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DuplicateGroupRow group)
        {
            var package = new DataPackage();
            package.SetText(group.AllPaths);
            Clipboard.SetContent(package);
        }
    }
}
