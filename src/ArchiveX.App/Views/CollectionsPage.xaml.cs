using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.Application.Organization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace ArchiveX.App.Views;

public sealed partial class CollectionsPage : Page
{
    private readonly ILocalizer _localizer;

    public CollectionsPage()
    {
        ViewModel = App.Services.GetRequiredService<CollectionsViewModel>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
        Loaded += (_, _) => CopyMembersButton.Visibility = MoveMembersButton.Visibility =
            ShowPowerTools ? Visibility.Visible : Visibility.Collapsed; // Phase 20 completion (ADR-154, ADR-166): power tools only

        // Keep the tree's highlight in step when the view model selects a node (after create or reload).
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CollectionsViewModel.Selected) && !ReferenceEquals(Tree.SelectedItem, ViewModel.Selected))
            {
                Tree.SelectedItem = ViewModel.Selected;
            }
        };
    }

    public CollectionsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadAsync();
    }

    private void OnItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args) =>
        ViewModel.Selected = args.InvokedItem as CollectionNode;

    /// <summary>Keyboard and assistive-technology selection does not raise ItemInvoked.</summary>
    private void OnTreeSelectionChanged(TreeView sender, TreeViewSelectionChangedEventArgs args) =>
        ViewModel.Selected = args.AddedItems.OfType<CollectionNode>().FirstOrDefault() ?? sender.SelectedItem as CollectionNode;

    private void OnTreeDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenSelected();

    private void OnTreeKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            ViewModel.Selected = Tree.SelectedItem as CollectionNode ?? ViewModel.Selected;
            OpenSelected();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete)
        {
            OnDeleteClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => OpenSelected();

    private void OpenSelected()
    {
        if (ViewModel.Selected is { } node)
        {
            Frame.Navigate(typeof(LibraryPage), LibraryScope.ForCollection(node.Id), Motion.DrillIn());
        }
    }

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ViewModel.LoadAsync();
    }

    private void OnNewInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        OnNewClick(sender, new RoutedEventArgs());
    }

    private async void OnNewClick(object sender, RoutedEventArgs e) => await CreateAsync(asChild: false);

    private async void OnNewChildClick(object sender, RoutedEventArgs e) => await CreateAsync(asChild: true);

    private async Task CreateAsync(bool asChild)
    {
        var name = await Dialogs.PromptTextAsync(XamlRoot, _localizer,
            asChild ? _localizer.GetString("Collections_NewChildTitle") : _localizer.GetString("Collections_NewTitle"),
            _localizer.GetString("Collections_NamePlaceholder"), _localizer.GetString("Common_Create"));
        if (name is not null)
        {
            await ViewModel.CreateAsync(name, asChild);
        }
    }

    private async void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } node)
        {
            return;
        }

        var name = await Dialogs.PromptTextAsync(XamlRoot, _localizer,
            _localizer.GetString("Collections_RenameTitle"), _localizer.GetString("Collections_NamePlaceholder"), _localizer.GetString("Common_Save"), node.Name);
        if (name is not null && name != node.Name)
        {
            await ViewModel.RenameSelectedAsync(name);
        }
    }

    private async void OnMoveClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } node)
        {
            return;
        }

        var targets = ViewModel.MoveTargets();
        var combo = new ComboBox
        {
            ItemsSource = targets,
            SelectedItem = targets.FirstOrDefault(t => t.Id == node.ParentId) ?? targets[0],
            Header = _localizer.Format("Collections_MoveHeader", node.Name),
            MinWidth = 320,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _localizer.GetString("Collections_MoveTitle"),
            Content = combo,
            PrimaryButtonText = _localizer.GetString("Collections_MoveButton"),
            CloseButtonText = _localizer.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary && combo.SelectedItem is FilterOption target && target.Id != node.ParentId)
        {
            await ViewModel.MoveSelectedAsync(target.Id);
        }
    }

    private async void OnCopyMembersClick(object sender, RoutedEventArgs e) => await TransferMembersAsync(CollectionTransferMode.Copy);

    private async void OnMoveMembersClick(object sender, RoutedEventArgs e) => await TransferMembersAsync(CollectionTransferMode.Move);

    /// <summary>Phase 20 completion (ADR-166): copies or moves the selected collection's memberships to a chosen manual collection.</summary>
    private static bool ShowPowerTools => App.Services.GetRequiredService<ArchiveX.Application.Settings.ISettingsService>().Current.AdvancedFeaturesEnabled;

    private async Task TransferMembersAsync(CollectionTransferMode mode)
    {
        if (!ShowPowerTools || ViewModel.Selected is not { } node)
        {
            return;
        }

        if (node.IsSmart && mode == CollectionTransferMode.Move)
        {
            ViewModel.ReportError(_localizer.GetString("Collections_TransferSmartMove"));
            return;
        }

        var targets = ViewModel.TransferTargets();
        if (targets.Count == 0)
        {
            ViewModel.ReportError(_localizer.GetString("Collections_TransferNoTargets"));
            return;
        }

        var combo = new ComboBox
        {
            ItemsSource = targets,
            SelectedItem = targets[0],
            Header = _localizer.Format("Collections_TransferHeader", node.Name),
            MinWidth = 320,
        };
        var explanation = new TextBlock
        {
            Text = _localizer.GetString(node.IsSmart ? "Collections_TransferSmartExplain" : "Collections_TransferExplain"),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 420,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _localizer.GetString(mode == CollectionTransferMode.Move ? "Collections_TransferMoveTitle" : "Collections_TransferCopyTitle"),
            Content = new StackPanel { Spacing = 12, Children = { combo, explanation } },
            PrimaryButtonText = _localizer.GetString(mode == CollectionTransferMode.Move ? "Collections_TransferMoveButton" : "Collections_TransferCopyButton"),
            CloseButtonText = _localizer.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary && combo.SelectedItem is FilterOption { Id: { } targetId })
        {
            await ViewModel.TransferSelectedAsync(targetId, mode);
        }
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Selected is not { } node)
        {
            return;
        }

        if (ViewModel.SelectedHasChildren)
        {
            ViewModel.ReportError(_localizer.GetString("Collections_HasChildrenError"));
            return;
        }

        var text = node.IsSmart
            ? _localizer.Format("Collections_DeleteSmartConfirmText", node.Name)
            : _localizer.Format("Collections_DeleteConfirmText", node.Name);
        if (await Dialogs.ConfirmAsync(XamlRoot, _localizer, _localizer.GetString("Collections_DeleteConfirmTitle"), text, _localizer.GetString("Collections_DeleteButton")))
        {
            await ViewModel.DeleteSelectedAsync();

            // CHECK2-013: the deleted node had focus; move it to the tree (or to "New collection" when the tree is now empty).
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (ViewModel.Roots.Count > 0)
                {
                    Tree.Focus(FocusState.Keyboard);
                }
                else
                {
                    NewCollectionButton.Focus(FocusState.Keyboard);
                }
            });
        }
    }
}
