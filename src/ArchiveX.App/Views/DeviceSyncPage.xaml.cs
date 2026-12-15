using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ArchiveX.App.Views;

/// <summary>
/// Devices &amp; sync (Phase 16). Pickers and dialogs live here; every decision is the user's: the pairing code is compared on screen,
/// an incoming file offer is shown with its files, size, collisions and free space and needs a destination folder and "Receive".
/// While this page is closed, incoming pairing requests and file offers are declined.
/// </summary>
public sealed partial class DeviceSyncPage : Page
{
    /// <summary>
    /// LAN transfer shipped hidden in v1.0 and v1.1 (ADR-170) because it had not been tested between two real PCs (Check #2 D).
    /// The lan-test branch turns it on for the two-PC test (CHECK2-007/008/019/026); keep it on in a release only after that test passes.
    /// </summary>
    internal const bool LanInThisRelease = true;

    private readonly ILocalizer _l;
    private readonly WindowContext _window;
    private bool _loading;

    public DeviceSyncPage()
    {
        ViewModel = App.Services.GetRequiredService<DeviceSyncViewModel>();
        _l = App.Services.GetRequiredService<ILocalizer>();
        _window = App.Services.GetRequiredService<WindowContext>();
        InitializeComponent();
    }

    public DeviceSyncViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.PairingPromptRequested += OnPairingPrompt;
        ViewModel.IncomingTransferRequested += OnIncomingTransfer;
        _loading = true;
        await ViewModel.LoadAsync();
        if (!LanInThisRelease && ViewModel.LanEnabled)
        {
            // A preview build may have left LAN transfer on; v1.0 turns it off so no receiving session can be started.
            await ViewModel.SetLanEnabledAsync(false);
        }

        LanCard.Visibility = LanInThisRelease ? Visibility.Visible : Visibility.Collapsed;
        TransferCard.Visibility = LanCard.Visibility;
        LanLaterText.Visibility = LanInThisRelease ? Visibility.Collapsed : Visibility.Visible;
        _loading = false;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.PairingPromptRequested -= OnPairingPrompt;
        ViewModel.IncomingTransferRequested -= OnIncomingTransfer;
        ViewModel.Dispose();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => ViewModel.Cancel();

    // ------------------------------------------------------------------ this device
    private async void OnSaveLabelClick(object sender, RoutedEventArgs e) => await ViewModel.SaveLabelAsync();

    private async void OnResetIdentityClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Sync_ResetTitle"), _l.GetString("Sync_ResetText"), _l.GetString("Sync_ResetPrimary")))
        {
            await ViewModel.ResetIdentityAsync();
        }
    }

    // ------------------------------------------------------------------ export
    private async void OnPreviewExportClick(object sender, RoutedEventArgs e) => await ViewModel.PreviewExportAsync();

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        var path = await PickSaveAsync(ViewModel.SuggestedExportName);
        if (path is not null)
        {
            await ViewModel.ExportAsync(path);
        }
    }

    private async Task<string?> PickSaveAsync(string name)
    {
        try
        {
            return await _window.PickSaveFileAsync(name, _l.GetString("Sync_PackageType"), PortableFormat.FileExtension);
        }
        catch (PickerUnavailableException ex)
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _l, _l.Format("Common_PickerFailed", ex.Message));
            return null;
        }
    }

    private async Task<string?> PickOneFileAsync()
    {
        try
        {
            var files = await _window.PickFilesAsync();
            return files.Count > 0 ? files[0] : null;
        }
        catch (PickerUnavailableException ex)
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _l, _l.Format("Common_PickerFailed", ex.Message));
            return null;
        }
    }

    // ------------------------------------------------------------------ import
    private async void OnOpenPackageClick(object sender, RoutedEventArgs e)
    {
        if (await PickOneFileAsync() is { } path)
        {
            await ViewModel.OpenPackageAsync(path);
        }
    }

    private async void OnOpenImportClick(object sender, RoutedEventArgs e)
    {
        if (ImportsList.SelectedItem is SyncImportRow { CanResume: true } row)
        {
            await ViewModel.ResumeImportAsync(row.Id);
        }
    }

    private async void OnReanalyzeClick(object sender, RoutedEventArgs e) => await ViewModel.UpdateImportOptionsAsync();

    private async void OnMoreConflictsClick(object sender, RoutedEventArgs e) => await ViewModel.LoadMoreConflictsAsync();

    private async void OnMoreChangesClick(object sender, RoutedEventArgs e) => await ViewModel.LoadMoreChangesAsync();

    private async void OnResolveSelectedClick(object sender, RoutedEventArgs e) => await ResolveAsync(sender, all: false);

    private async void OnResolveAllClick(object sender, RoutedEventArgs e) => await ResolveAsync(sender, all: true);

    private async Task ResolveAsync(object sender, bool all)
    {
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            await ViewModel.ResolveAsync((ConflictResolution)value, all);
        }
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, _l, _l.GetString("Sync_ApplyTitle"), _l.GetString("Sync_ApplyText"), _l.GetString("Sync_ApplyPrimary")))
        {
            await ViewModel.ApplyImportAsync();
        }
    }

    private async void OnDiscardClick(object sender, RoutedEventArgs e) => await ViewModel.DiscardImportAsync();

    // ------------------------------------------------------------------ LAN
    private async void OnLanToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || LanToggle.IsOn == ViewModel.LanEnabled)
        {
            return;
        }

        await ViewModel.SetLanEnabledAsync(LanToggle.IsOn);
    }

    private async void OnStartReceivingClick(object sender, RoutedEventArgs e) => await ViewModel.StartReceivingAsync();

    private async void OnStopReceivingClick(object sender, RoutedEventArgs e) => await ViewModel.StopReceivingAsync();

    private async void OnPairClick(object sender, RoutedEventArgs e) => await ViewModel.PairAsync();

    private async void OnRevokeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedPeer is { } peer
            && await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Sync_RevokeTitle"), _l.Format("Sync_RevokeText", peer.Label), _l.GetString("Sync_RevokePrimary")))
        {
            await ViewModel.RevokeAsync();
        }
    }

    private async void OnSendMetadataClick(object sender, RoutedEventArgs e)
    {
        if (await PickOneFileAsync() is { } path)
        {
            await ViewModel.SendMetadataAsync(path);
        }
    }

    private async void OnReviewInboxClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedInbox is { } row)
        {
            await ViewModel.OpenReceivedPackageAsync(row); // SR-04: received over the authenticated LAN session
        }
    }

    private async void OnRemoveInboxClick(object sender, RoutedEventArgs e) => await ViewModel.RemoveInboxAsync();

    private async void OnPairingPrompt(object? sender, PairingPrompt prompt)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = _l.Format("Sync_PairPromptText", prompt.RemoteLabel), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = prompt.Code[..3] + " " + prompt.Code[3..],
            FontSize = 40,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsTextSelectionEnabled = true,
        });
        panel.Children.Add(new TextBlock { Text = _l.Format("Sync_PairPromptKey", prompt.RemoteShortPin), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        panel.Children.Add(new TextBlock { Text = _l.GetString("Sync_PairPromptHelp"), TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _l.GetString("Sync_PairPromptTitle"),
            Content = panel,
            PrimaryButtonText = _l.GetString("Sync_PairPromptMatch"),
            CloseButtonText = _l.GetString("Sync_PairPromptDiffer"),
            DefaultButton = ContentDialogButton.Close,
        };
        prompt.Confirm(await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary);
    }

    private async void OnIncomingTransfer(object? sender, IncomingTransferRequest request)
    {
        string? destination = request.PreviousDestination is { } previous && Directory.Exists(previous) ? previous : null;
        var lines = new StackPanel { Spacing = 4 };
        var pathText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        void Render()
        {
            lines.Children.Clear();
            foreach (var line in ViewModel.DescribeOffer(request, destination))
            {
                lines.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
            }

            pathText.Text = destination is null ? _l.GetString("Sync_OfferNoDestination") : _l.Format("Sync_OfferDestination", destination);
        }

        var choose = new Button { Content = _l.GetString("Sync_OfferChooseFolder") };
        var panel = new StackPanel { Spacing = 10, MaxWidth = 520 };
        panel.Children.Add(new ScrollViewer { Content = lines, MaxHeight = 320 });
        panel.Children.Add(pathText);
        panel.Children.Add(choose);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _l.GetString(request.IsResume ? "Sync_OfferResumeTitle" : "Sync_OfferTitle"),
            Content = panel,
            PrimaryButtonText = _l.GetString("Sync_OfferReceive"),
            CloseButtonText = _l.GetString("Sync_OfferDecline"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = destination is not null,
        };
        choose.Click += async (_, _) =>
        {
            try
            {
                if (await _window.PickFolderAsync() is { } folder)
                {
                    destination = folder;
                    dialog.IsPrimaryButtonEnabled = true;
                    Render();
                }
            }
            catch (PickerUnavailableException)
            {
            }
        };
        Render();
        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary && destination is not null)
        {
            request.Approve(destination);
        }
        else
        {
            request.Decline();
        }
    }

    // ------------------------------------------------------------------ transfers
    private async void OnPlanClick(object sender, RoutedEventArgs e) => await ViewModel.PlanTransferAsync();

    private async void OnSendFilesClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmAsync(XamlRoot, _l, _l.GetString("Sync_SendTitle"), string.Join(Environment.NewLine, ViewModel.TransferPreviewLines), _l.GetString("Sync_SendPrimary")))
        {
            await ViewModel.SendPlanAsync();
        }
    }

    private async void OnResumeTransferClick(object sender, RoutedEventArgs e) => await ViewModel.ResumeTransferAsync();

    private async void OnDiscardTransferClick(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.ConfirmConsequentialAsync(XamlRoot, _l, _l.GetString("Sync_DiscardTransferTitle"), _l.GetString("Sync_DiscardTransferText"), _l.GetString("Sync_DiscardTransferPrimary")))
        {
            await ViewModel.DiscardTransferAsync();
        }
    }
}
