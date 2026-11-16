using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace ArchiveX.App.Views;

public sealed partial class DiagnosticsPage : Page
{
    private readonly WindowContext _window;
    private readonly ILocalizer _localizer;

    public DiagnosticsPage()
    {
        ViewModel = App.Services.GetRequiredService<DiagnosticsViewModel>();
        _window = App.Services.GetRequiredService<WindowContext>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public DiagnosticsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private void OnOpenLogsClick(object sender, RoutedEventArgs e) => ViewModel.OpenLogFolder();

    private async void OnCopyClick(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(await ViewModel.BuildSummaryAsync());
        Clipboard.SetContent(package);
        ViewModel.ReportCopied();
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e) => await ViewModel.CheckDatabaseAsync();

    private async void OnClearCacheClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Diagnostics_ClearConfirmTitle"),
            _localizer.GetString("Diagnostics_ClearConfirmText"), _localizer.GetString("Diagnostics_ClearConfirmButton")))
        {
            await ViewModel.ClearCacheAsync();
        }
    }

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        string? path;
        try
        {
            path = await _window.PickSaveFileAsync(DiagnosticsViewModel.SuggestedReportName, _localizer.GetString("Diagnostics_FileType"), ".json");
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportError(_localizer.Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (path is not null)
        {
            await ViewModel.ExportAsync(path);
        }
    }
}
