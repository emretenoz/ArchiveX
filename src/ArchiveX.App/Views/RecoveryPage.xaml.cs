using System.Globalization;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class RecoveryPage : Page
{
    private readonly ILocalizer _localizer;

    public RecoveryPage()
    {
        ViewModel = App.Services.GetRequiredService<RecoveryViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public RecoveryViewModel ViewModel { get; }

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

    private static T? Row<T>(object sender) where T : class => (sender as FrameworkElement)?.DataContext as T;

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private async void OnResumeClick(object sender, RoutedEventArgs e)
    {
        if (Row<JobRow>(sender) is { } row)
        {
            await ViewModel.ResumeAsync(row);
        }
    }

    private async void OnRetryClick(object sender, RoutedEventArgs e)
    {
        if (Row<JobRow>(sender) is { } row)
        {
            await ViewModel.RetryAsync(row);
        }
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (Row<JobRow>(sender) is { } row && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Tasks_CancelConfirmTitle"),
            _localizer.Format("Tasks_CancelConfirmText", row.Title), _localizer.GetString("Tasks_CancelConfirmButton")))
        {
            await ViewModel.CancelAsync(row);
        }
    }

    private async void OnDismissClick(object sender, RoutedEventArgs e)
    {
        if (Row<JobRow>(sender) is { } row)
        {
            await ViewModel.DismissAsync(row);
        }
    }

    private async void OnReimportClick(object sender, RoutedEventArgs e)
    {
        if (Row<ImportRecoveryRow>(sender) is { } row)
        {
            await ViewModel.ReimportAsync(row);
        }
    }

    private void OnOpenIntegrityClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(IntegrityPage), NavigationCatalog.Integrity);

    private async void OnFindArtifactsClick(object sender, RoutedEventArgs e) => await ViewModel.FindArtifactsAsync();

    /// <summary>Destructive: lists every affected path, explains the consequence and needs an explicit confirmation.</summary>
    private async void OnRemoveArtifactsClick(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.SelectedArtifacts;
        if (selected.Count == 0)
        {
            return;
        }

        var list = string.Join(Environment.NewLine, selected.Take(25).Select(a => "• " + a.Path));
        if (selected.Count > 25)
        {
            list += Environment.NewLine + _localizer.Format("Recovery_AndMore", selected.Count - 25);
        }

        var content = new StackPanel { Spacing = 8, MaxWidth = 560 };
        content.Children.Add(new TextBlock { Text = _localizer.Format("Recovery_CleanupConfirmText", selected.Count), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 240,
            Content = new TextBlock { Text = list, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 },
        });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _localizer.GetString("Recovery_CleanupConfirmTitle"),
            Content = content,
            PrimaryButtonText = _localizer.GetString("Recovery_CleanupConfirmButton"),
            CloseButtonText = _localizer.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteArtifactsAsync(selected);
        }
    }

    private async void OnCreateBackupClick(object sender, RoutedEventArgs e) => await ViewModel.CreateBackupAsync();

    private async void OnValidateClick(object sender, RoutedEventArgs e)
    {
        if (Row<BackupRow>(sender) is { } row)
        {
            await ViewModel.ValidateAsync(row);
        }
    }

    /// <summary>
    /// Restore is staged: the backup is validated now, the user confirms the consequences, and the switch happens at the next
    /// start with the current database preserved. Nothing changes while ArchiveX is running.
    /// </summary>
    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (Row<BackupRow>(sender) is not { } row || await ViewModel.ValidateAsync(row) is not { IsRestorable: true } validation)
        {
            return;
        }

        var text = _localizer.Format("Recovery_RestoreConfirmText", row.Name, row.When,
            validation.Items.ToString("N0", CultureInfo.CurrentCulture), validation.Blobs.ToString("N0", CultureInfo.CurrentCulture),
            validation.Collections.ToString("N0", CultureInfo.CurrentCulture), validation.Tags.ToString("N0", CultureInfo.CurrentCulture));
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_RestoreConfirmTitle"), text,
            _localizer.GetString("Recovery_RestoreConfirmButton")))
        {
            await ViewModel.ScheduleRestoreAsync(validation);
        }
    }

    private async void OnCancelRestoreClick(object sender, RoutedEventArgs e) => await ViewModel.CancelScheduledRestoreAsync();
}
