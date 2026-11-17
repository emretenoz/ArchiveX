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

public sealed partial class RecoveryPage : Page, ILeaveGuard
{
    private readonly ILocalizer _localizer;

    public RecoveryPage()
    {
        ViewModel = App.Services.GetRequiredService<RecoveryViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public RecoveryViewModel ViewModel { get; }

    /// <summary>Leaving cancels a backup being written (no partial backup is kept): ask first.</summary>
    public (string Title, string Text, string Leave)? LeaveWarning => ViewModel.IsBackingUp
        ? (_localizer.GetString("Leave_BackupTitle"), _localizer.GetString("Leave_BackupText"), _localizer.GetString("Leave_Leave"))
        : null;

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

    private void OnOpenIntegrityClick(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(IntegrityPage), NavigationKeys.Integrity);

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
        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.DeleteArtifactsAsync(selected);
        }
    }

    private async void OnCreateBackupClick(object sender, RoutedEventArgs e) => await ViewModel.CreateBackupAsync();

    private void OnCancelBackupClick(object sender, RoutedEventArgs e) => ViewModel.CancelBackup();

    private async void OnCheckStorageClick(object sender, RoutedEventArgs e) => await ViewModel.CheckStorageAsync();

    /// <summary>Phase 10: the user points at their own copy; it is only read, and a file is used only when its SHA-256 matches.</summary>
    private async void OnRestoreBlobsClick(object sender, RoutedEventArgs e)
    {
        string? folder;
        try
        {
            folder = await App.Services.GetRequiredService<WindowContext>().PickFolderAsync();
        }
        catch (PickerUnavailableException ex)
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _localizer, _localizer.Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (folder is not null && await Dialogs.ConfirmAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_RestoreBlobsConfirmTitle"),
            _localizer.Format("Recovery_RestoreBlobsConfirmText", folder), _localizer.GetString("Recovery_RestoreBlobsConfirmButton")))
        {
            await ViewModel.RestoreBlobsAsync(folder);
        }
    }

    /// <summary>Phase 10: the database is damaged and closed; the newest verified backup is offered first.</summary>
    private async void OnRestoreLatestClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Backups.FirstOrDefault(b => b.IsProtected) is { } latest)
        {
            await RestoreAsync(latest);
        }
        else
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_NoVerifiedBackup"));
        }
    }

    /// <summary>Phase 10: consequential and explicit: a copy of the damaged files is preserved before continuing to use them.</summary>
    private async void OnAcceptDamagedClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_AcceptDamagedTitle"),
            _localizer.GetString("Recovery_AcceptDamagedConfirm"), _localizer.GetString("Recovery_AcceptDamagedButtonText")))
        {
            await ViewModel.AcceptDamagedAsync();
        }
    }

    /// <summary>Phase 10: retention is applied only to the exact list shown, after a confirmation that defaults to Cancel.</summary>
    private async void OnCleanupBackupsClick(object sender, RoutedEventArgs e)
    {
        var plan = await ViewModel.PlanRetentionAsync();
        if (plan.ToDelete.Count == 0)
        {
            await Dialogs.ConfirmAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_CleanupBackupsTitle"),
                _localizer.GetString(plan.ProtectedFileName is null ? "Recovery_RetentionNoVerified" : "Recovery_RetentionNothing"), _localizer.GetString("Common_Ok"));
            return;
        }

        var list = string.Join(Environment.NewLine, plan.ToDelete.Select(b => "• " + b.FileName));
        var text = _localizer.Format("Recovery_RetentionConfirmText", plan.ToDelete.Count, plan.ProtectedFileName ?? string.Empty) + Environment.NewLine + Environment.NewLine + list;
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_CleanupBackupsTitle"), text, _localizer.GetString("Recovery_RetentionConfirmButton")))
        {
            await ViewModel.ApplyRetentionAsync(plan);
        }
    }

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
        if (Row<BackupRow>(sender) is { } row)
        {
            await RestoreAsync(row);
        }
    }

    /// <summary>Phase 10: validated and compared with the current catalog (preview); the consequences are listed before confirming.</summary>
    private async Task RestoreAsync(BackupRow row)
    {
        if (await ViewModel.PreviewRestoreAsync(row) is not { } preview)
        {
            return;
        }

        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Recovery_RestoreConfirmTitle"), ViewModel.DescribeRestore(row, preview),
            _localizer.GetString("Recovery_RestoreConfirmButton")))
        {
            await ViewModel.ScheduleRestoreAsync(preview.Backup);
        }
    }

    private async void OnCancelRestoreClick(object sender, RoutedEventArgs e) => await ViewModel.CancelScheduledRestoreAsync();
}
