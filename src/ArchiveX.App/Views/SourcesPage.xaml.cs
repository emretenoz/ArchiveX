using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

public sealed partial class SourcesPage : Page
{
    private readonly WindowContext _window;
    private readonly ILocalizer _localizer;

    public SourcesPage()
    {
        ViewModel = App.Services.GetRequiredService<SourcesViewModel>();
        _window = App.Services.GetRequiredService<WindowContext>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();

        // Phase 15: storage state changes reload the list while it is shown; the reload rebuilds the rows, so the list's own
        // selection is put back from the view model (otherwise the buttons stay enabled for a row that no longer looks selected).
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SourcesViewModel.Selected) && !ReferenceEquals(SourcesList.SelectedItem, ViewModel.Selected))
            {
                SourcesList.SelectedItem = ViewModel.Selected;
            }
        };
    }

    public SourcesViewModel ViewModel { get; }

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

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            return await _window.PickFolderAsync();
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportError(_localizer.Format("Common_PickerFailed", ex.Message));
            return null;
        }
    }

    private async void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is { } folder)
        {
            if (await ViewModel.ReviewNewFolderAsync(folder) is not { } review)
            {
                await ViewModel.AddFolderAsync(folder);
            }
            else if (await ExclusionsDialog.ShowAsync(XamlRoot, _localizer, review,
                async () => await PickFolderAsync() is { } picked ? ViewModel.RelativeToRoot(folder, picked) : null, adding: true) is { } chosen)
            {
                await ViewModel.AddFolderAsync(folder, chosen);
            }
        }
    }

    private async void OnRescanClick(object sender, RoutedEventArgs e) => await ViewModel.RescanSelectedAsync();

    private async void OnCheckClick(object sender, RoutedEventArgs e) => await ViewModel.CheckSelectedAsync();

    private void OnCancelScanClick(object sender, RoutedEventArgs e) => ViewModel.CancelScan();

    private void OnPauseScanClick(object sender, RoutedEventArgs e) => ViewModel.PauseScan();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.Selected = SourcesList.SelectedItem as SourceRow;

    /// <summary>The folder moved or its drive got another letter: the user points ArchiveX at it.</summary>
    private async void OnLocateClick(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync() is { } folder)
        {
            await RelocateAsync(folder);
        }
    }

    private async void OnUseCandidateClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected?.RawCandidate is { } candidate)
        {
            await RelocateAsync(candidate);
        }
    }

    /// <summary>"This is my folder": adopt the storage now answering at the registered path.</summary>
    private async void OnConfirmIdentityClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected?.RawRoot is { } root)
        {
            await RelocateAsync(root);
        }
    }

    private async Task RelocateAsync(string folder)
    {
        if (ViewModel.Selected is not { } selected || await ViewModel.PrepareRelocationAsync(folder) is not { } check)
        {
            return;
        }

        var confirmed = false;
        if (check.NeedsConfirmation)
        {
            // Consequential: ArchiveX cannot tell that this is the same storage. Default is Cancel.
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = _localizer.GetString("Sources_RelocateConfirmTitle"),
                Content = new TextBlock
                {
                    Text = _localizer.Format("Sources_RelocateConfirmText", folder, selected.Name, ViewModel.MatchReason(check)),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = _localizer.GetString("Sources_RelocateConfirmButton"),
                CloseButtonText = _localizer.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                return;
            }

            confirmed = true;
        }

        await ViewModel.RelocateSelectedAsync(folder, confirmed);
    }

    private async void OnExclusionsClick(object sender, RoutedEventArgs e)
    {
        if (await ViewModel.LoadExclusionsAsync() is not { } editor)
        {
            return;
        }

        var settings = await ExclusionsDialog.ShowAsync(XamlRoot, _localizer, editor,
            async () => await PickFolderAsync() is { } folder ? ViewModel.RelativeToRoot(editor.Root, folder) : null);
        if (settings is null || await ViewModel.PreviewExclusionsAsync(editor.SourceId, settings) is not { } change)
        {
            return;
        }

        if (change.ToTrash > 0)
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = _localizer.GetString("Exclusions_ConfirmTitle"),
                Content = new TextBlock
                {
                    Text = _localizer.Format("Exclusions_ConfirmText", change.ToTrash.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)),
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = _localizer.GetString("Exclusions_Save"),
                CloseButtonText = _localizer.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };
            if (await Dialogs.ShowAsync(confirm) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        await ViewModel.SaveExclusionsAsync(editor.SourceId, settings);
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } selected)
        {
            return;
        }

        if (!selected.HasItems)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = _localizer.GetString("Sources_RemoveConfirmTitle"),
                Content = _localizer.Format("Sources_RemoveConfirmText", selected.Name, selected.RootPath),
                PrimaryButtonText = _localizer.GetString("Sources_RemoveConfirmButton"),
                CloseButtonText = _localizer.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
            {
                await ViewModel.RemoveSelectedAsync();
            }

            return;
        }

        var preview = await ViewModel.PreviewRemovalAsync(selected.Id);
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _localizer.GetString("Sources_RemoveItemsTitle"),
            Content = new TextBlock
            {
                Text = _localizer.Format("Sources_RemoveItemsText", preview.ItemsToTrash.ToString("N0", culture), selected.Name,
                    preview.ItemsWithOtherCopies.ToString("N0", culture)),
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = _localizer.GetString("Sources_RemoveItemsButton"),
            CloseButtonText = _localizer.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await Dialogs.ShowAsync(confirm) == ContentDialogResult.Primary)
        {
            await ViewModel.RemoveSelectedWithItemsAsync();
        }
    }
}
