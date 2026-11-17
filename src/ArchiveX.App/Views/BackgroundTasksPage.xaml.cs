using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class BackgroundTasksPage : Page
{
    private readonly ILocalizer _localizer;

    public BackgroundTasksPage()
    {
        ViewModel = App.Services.GetRequiredService<BackgroundTasksViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public BackgroundTasksViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // "Tasks:Attention" (from the Integrity Center) opens the failures filter.
        if (e.Parameter is string p && p.EndsWith(":Attention", StringComparison.Ordinal))
        {
            ViewModel.Filter = BackgroundTasksViewModel.FilterAttention;
        }

        ViewModel.Attach();
        await ViewModel.LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.Detach();
        base.OnNavigatedFrom(e);
    }

    private static JobRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as JobRow;

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ViewModel.LoadAsync();

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ViewModel.PauseAsync(row);
        }
    }

    private async void OnResumeClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ViewModel.ResumeAsync(row);
        }
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ViewModel.RetryAsync(row);
        }
    }

    private async void OnDismissClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ViewModel.DismissAsync(row);
        }
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row)
        {
            return;
        }

        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Tasks_CancelConfirmTitle"),
            _localizer.Format("Tasks_CancelConfirmText", row.Title), _localizer.GetString("Tasks_CancelConfirmButton")))
        {
            await ViewModel.CancelAsync(row);
        }
    }

    private async void OnDetailsClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row)
        {
            return;
        }

        var text = await ViewModel.DescribeAsync(row);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = row.Title,
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 560 },
            },
            CloseButtonText = _localizer.GetString("Common_Close"),
            DefaultButton = ContentDialogButton.Close,
        };
        await Dialogs.ShowAsync(dialog);
    }
}
