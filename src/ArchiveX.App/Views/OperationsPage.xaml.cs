using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>Phase 19: file operations, their per-file results, and resume / roll back for unfinished ones. Logic is in the view model.</summary>
public sealed partial class OperationsPage : Page
{
    private readonly ILocalizer _localizer;

    public OperationsPage()
    {
        ViewModel = App.Services.GetRequiredService<FileOperationsViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public FileOperationsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Attach();
        UndoHint.Visibility = ViewModel.ShowPowerTools ? Visibility.Visible : Visibility.Collapsed; // Phase 20 (ADR-154)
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

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((sender as ListView)?.SelectedItem is FileOperationRow row)
        {
            await ViewModel.LoadDetailsAsync(row);
        }
    }

    private static FileOperationRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as FileOperationRow;

    private async void OnResumeClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ViewModel.ResumeAsync(row);
        }
    }

    private async void OnRollBackClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Operations_RollBackTitle"),
                _localizer.Format("Operations_RollBackText", row.Title), _localizer.GetString("Operations_RollBackConfirm")))
        {
            await ViewModel.RollBackAsync(row);
        }
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ViewModel.PauseAsync(row);
        }
    }

    // ------------------------------------------------------------------ Phase 20: undo and redo (always previewed and approved)

    private async void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            await ReviewAsync(ViewModel.PlanUndoAsync(row));
        }
    }

    private async void OnUndoInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.ShowPowerTools || Dialogs.IsOpen)
        {
            return;
        }

        args.Handled = true;
        await ReviewAsync(ViewModel.PlanUndoAsync(ViewModel.Selected));
    }

    private async void OnRedoInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.ShowPowerTools || Dialogs.IsOpen)
        {
            return;
        }

        args.Handled = true;
        await ReviewAsync(ViewModel.PlanRedoAsync(ViewModel.Selected));
    }

    private async Task ReviewAsync(Task<PlanAttempt?> planning)
    {
        if (await planning is not { } attempt)
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _localizer, _localizer.GetString("FileOp_NothingToUndo"));
            return;
        }

        if (await FileOperationDialogs.ReviewAndApproveAsync(XamlRoot, _localizer, ViewModel.Launcher, attempt) is not null)
        {
            await ViewModel.LoadAsync();
        }
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _localizer, _localizer.GetString("Operations_CancelTitle"),
                _localizer.GetString("Operations_CancelText"), _localizer.GetString("Operations_CancelConfirm")))
        {
            await ViewModel.CancelAsync(row);
        }
    }
}
