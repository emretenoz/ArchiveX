using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>Check #2 (CHECK2-001): ArchiveX Trash with Restore (keyboard: select with arrows/Shift/Ctrl+A, Tab to Restore).</summary>
public sealed partial class TrashPage : Page
{
    public TrashPage()
    {
        ViewModel = App.Services.GetRequiredService<TrashViewModel>();
        InitializeComponent();
    }

    public TrashViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ViewModel.SelectedCount = TrashList.SelectedItems.Count;

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        var ids = TrashList.SelectedItems.OfType<TrashRow>().Select(r => r.Id).ToList();
        await ViewModel.RestoreAsync(ids);
        ViewModel.SelectedCount = TrashList.SelectedItems.Count;

        // The Restore button is disabled once nothing is selected, which would drop keyboard focus: move it somewhere predictable.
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
