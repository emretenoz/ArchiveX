using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Domain.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>
/// Check #2 (CHECK2-001): ArchiveX Trash with Restore. Keyboard: select with arrows/Shift/Ctrl+A, then Tab reaches Restore and
/// Locate folder… (the actions follow the list). RA-01: "Locate folder…" brings a removed folder back at its new place.
/// </summary>
public sealed partial class TrashPage : Page
{
    private readonly WindowContext _window;
    private readonly ILocalizer _localizer;

    public TrashPage()
    {
        ViewModel = App.Services.GetRequiredService<TrashViewModel>();
        _window = App.Services.GetRequiredService<WindowContext>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
    }

    public TrashViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => SyncSelection();

    private void SyncSelection()
    {
        ViewModel.SelectedCount = TrashList.SelectedItems.Count;
        ViewModel.HasLocatableSelection = TrashViewModel.LocatableFolder(TrashList.SelectedItems.OfType<TrashRow>()) is not null;
    }

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        var ids = TrashList.SelectedItems.OfType<TrashRow>().Select(r => r.Id).ToList();
        await ViewModel.RestoreAsync(ids);
        AfterAction();
    }

    private async void OnLocateClick(object sender, RoutedEventArgs e)
    {
        if (TrashViewModel.LocatableFolder(TrashList.SelectedItems.OfType<TrashRow>()) is not { } removed)
        {
            return;
        }

        string? folder;
        try
        {
            folder = await _window.PickFolderAsync();
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportError(_localizer.Format("Common_PickerFailed", ex.Message));
            return;
        }

        if (folder is null || await ViewModel.PrepareLocateAsync(removed.Id, folder) is not { } check)
        {
            LocateButton.Focus(FocusState.Programmatic);
            return;
        }

        var confirmed = false;
        if (check.NeedsConfirmation)
        {
            // Consequential: ArchiveX cannot tell that this is the removed folder. Default is Cancel.
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = _localizer.GetString("Sources_RelocateConfirmTitle"),
                Content = new TextBlock
                {
                    Text = _localizer.Format("Trash_LocateConfirmText", UntrustedText.ForDisplay(folder, 400), removed.Folder, ViewModel.MatchReason(check.Match)),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = _localizer.GetString("Sources_RelocateConfirmButton"),
                CloseButtonText = _localizer.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                LocateButton.Focus(FocusState.Programmatic);
                return;
            }

            confirmed = true;
        }

        await ViewModel.LocateAsync(removed.Id, folder, confirmed);
        AfterAction();
    }

    private void AfterAction()
    {
        SyncSelection();

        // The action buttons are disabled once nothing is selected, which would drop keyboard focus: move it somewhere predictable.
        if (ViewModel.Entries.Count > 0)
        {
            TrashList.Focus(FocusState.Programmatic);
        }
        else
        {
            RefreshButton.Focus(FocusState.Programmatic);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ViewModel.LoadAsync();

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private async void OnMoreClick(object sender, RoutedEventArgs e) => await ViewModel.LoadMoreAsync();
}
