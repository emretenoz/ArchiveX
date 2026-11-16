using System.Numerics;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace ArchiveX.App.Views;

/// <summary>
/// All Files, Managed Archive, Favorites, Recent, and the view of one collection or tag
/// (same page, different scope passed as the navigation parameter).
/// </summary>
public sealed partial class LibraryPage : Page
{
    private readonly WindowContext _window;
    private readonly ILocalizer _localizer;

    public LibraryPage()
    {
        ViewModel = App.Services.GetRequiredService<LibraryViewModel>();
        _window = App.Services.GetRequiredService<WindowContext>();
        _localizer = App.Services.GetRequiredService<ILocalizer>();
        InitializeComponent();
        AttachFilterPanelAnimations();
        Overlay.ViewModel = ViewModel.Preview;

        // ListView marks Enter as handled (item invocation), so listen to handled key events too.
        ItemsList.AddHandler(KeyDownEvent, new KeyEventHandler(OnItemsKeyDown), handledEventsToo: true);
        Overlay.CloseRequested += async (_, _) => await ClosePreviewAsync();
        Overlay.NavigateRequested += async (_, delta) => await NavigatePreviewAsync(delta);
    }

    public LibraryViewModel ViewModel { get; }

    private bool IsPreviewOpen => Overlay.Visibility == Visibility.Visible;

    private ItemRow? _previewRow;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.SelectionRestoreRequested -= OnSelectionRestoreRequested;
        ViewModel.SelectionRestoreRequested += OnSelectionRestoreRequested;
        var scope = LibraryScope.FromParameter(e.Parameter as string);
        await ViewModel.InitializeAsync(scope);
    }

    protected override async void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.SelectionRestoreRequested -= OnSelectionRestoreRequested;
        if (IsPreviewOpen)
        {
            await ClosePreviewAsync(); // releases the session's file handle
        }
    }

    // ------------------------------------------------------------------ thumbnails and preview

    /// <summary>After a refresh, re-selects the rows that were selected before and are still listed.</summary>
    private void OnSelectionRestoreRequested(object? sender, IReadOnlyList<ItemRow> rows)
    {
        foreach (var row in rows)
        {
            ItemsList.SelectedItems.Add(row);
        }
    }

    /// <summary>Rows request their thumbnail when they appear and cancel it (and drop the bitmap) when recycled.</summary>
    private void OnItemContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not ItemRow row)
        {
            return;
        }

        if (args.InRecycleQueue)
        {
            row.CancelThumbnail();
            return;
        }

        if (args.Phase == 0)
        {
            args.RegisterUpdateCallback(OnItemContainerContentChanging); // after text, so scrolling stays smooth
            return;
        }

        var width = (int)Math.Ceiling(44 * (XamlRoot?.RasterizationScale ?? 1.0));
        _ = ViewModel.LoadRowThumbnailAsync(row, width);
    }

    private async void OnItemsDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ItemRow row)
        {
            e.Handled = true;
            await OpenPreviewAsync(row);
        }
    }

    private async void OnItemsKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ItemsList.SelectedItems.Count == 1 && ItemsList.SelectedItem is ItemRow row)
        {
            e.Handled = true;
            await OpenPreviewAsync(row);
        }
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        if (ItemsList.SelectedItems.Count == 1 && ItemsList.SelectedItem is ItemRow row)
        {
            await OpenPreviewAsync(row);
        }
    }

    private async void OnOpenExternallyClick(object sender, RoutedEventArgs e)
    {
        if (ItemsList.SelectedItem is not ItemRow row)
        {
            return;
        }

        try
        {
            await App.Services.GetRequiredService<ExternalOpen>().OpenAsync(row.Id, ViewModel.SelectedExtension);
        }
        catch (Exception ex) when (ex is ArchiveX.Application.Preview.PreviewException or InvalidOperationException)
        {
            ViewModel.ReportError(_localizer.Format("Preview_OpenExternallyFailed", ex.Message));
        }
    }

    private async Task OpenPreviewAsync(ItemRow row)
    {
        _previewRow = row;
        if (!IsPreviewOpen)
        {
            Overlay.Visibility = Visibility.Visible;
            LibraryContent.IsHitTestVisible = false;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(LibraryContent, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            Overlay.FocusDefault();
        }

        Overlay.StopMedia();
        var (position, count) = ViewModel.PositionOf(row);
        await ViewModel.Preview.OpenAsync(row.Id, row.Name, LibraryItemExtension(row.Name), position, count);
    }

    private static string LibraryItemExtension(string name) => ArchiveX.Domain.Library.LibraryItem.ExtensionOf(name);

    /// <summary>Previous/next moves the list selection too, so the details pane and the list stay in step.</summary>
    private async Task NavigatePreviewAsync(int delta)
    {
        if (_previewRow is null)
        {
            return;
        }

        var index = ViewModel.Items.IndexOf(_previewRow) + delta;
        while (index >= ViewModel.Items.Count && ViewModel.Items.HasMoreItems)
        {
            await ViewModel.Items.LoadNextPageAsync();
        }

        if (index < 0 || index >= ViewModel.Items.Count)
        {
            return;
        }

        var row = ViewModel.Items[index];
        ItemsList.SelectedItems.Clear();
        ItemsList.SelectedItem = row;
        ItemsList.ScrollIntoView(row);
        await OpenPreviewAsync(row);
    }

    private async Task ClosePreviewAsync()
    {
        Overlay.StopMedia();
        await ViewModel.Preview.CloseAsync();
        Overlay.Visibility = Visibility.Collapsed;
        LibraryContent.IsHitTestVisible = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(LibraryContent, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        if (_previewRow is not null && ItemsList.ContainerFromItem(_previewRow) is ListViewItem container)
        {
            container.Focus(FocusState.Keyboard);
        }
        else
        {
            ItemsList.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>Fade and slide the filter panel in and out (WinUI Visibility changes have no transition of their own).</summary>
    private void AttachFilterPanelAnimations()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(FilterPanel, true);
        var compositor = ElementCompositionPreview.GetElementVisual(FilterPanel).Compositor;

        var show = compositor.CreateAnimationGroup();
        show.Add(Scalar(compositor, "Opacity", 0f, 1f, 167));
        show.Add(Offset(compositor, new Vector3(0, -8, 0), Vector3.Zero, 167));

        var hide = compositor.CreateAnimationGroup();
        hide.Add(Scalar(compositor, "Opacity", 1f, 0f, 100));
        hide.Add(Offset(compositor, Vector3.Zero, new Vector3(0, -8, 0), 100));

        ElementCompositionPreview.SetImplicitShowAnimation(FilterPanel, show);
        ElementCompositionPreview.SetImplicitHideAnimation(FilterPanel, hide);
    }

    private static ScalarKeyFrameAnimation Scalar(Compositor compositor, string target, float from, float to, int ms)
    {
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Target = target;
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to);
        animation.Duration = TimeSpan.FromMilliseconds(ms);
        return animation;
    }

    private static Vector3KeyFrameAnimation Offset(Compositor compositor, Vector3 from, Vector3 to, int ms)
    {
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.Target = "Translation";
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to);
        animation.Duration = TimeSpan.FromMilliseconds(ms);
        return animation;
    }

    // ------------------------------------------------------------------ search

    private void OnFindInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsPreviewOpen)
        {
            return; // the preview has its own Ctrl+F
        }

        args.Handled = true;
        SearchBox.Focus(FocusState.Keyboard);
    }

    private async void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        await ViewModel.SearchNowAsync();

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && ViewModel.SearchText.Length > 0)
        {
            ViewModel.SearchText = string.Empty;
            e.Handled = true;
        }
    }

    private void OnClearFiltersClick(object sender, RoutedEventArgs e) => ViewModel.ClearFilters();

    private async void OnSaveSmartClick(object sender, RoutedEventArgs e)
    {
        var name = await Dialogs.PromptTextAsync(XamlRoot, _localizer,
            _localizer.GetString("Library_SaveSmartTitle"), _localizer.GetString("Collections_NamePlaceholder"), _localizer.GetString("Common_Save"));
        if (name is not null)
        {
            await ViewModel.SaveAsSmartCollectionAsync(name);
        }
    }

    private async void OnUpdateSmartClick(object sender, RoutedEventArgs e) => await ViewModel.UpdateSmartCollectionAsync();

    // ------------------------------------------------------------------ list and import

    private async void OnImportClick(object sender, RoutedEventArgs e) => await ImportAsync();

    private async void OnImportInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsPreviewOpen)
        {
            return;
        }

        args.Handled = true;
        await ImportAsync();
    }

    private async Task ImportAsync()
    {
        if (ViewModel.IsImporting)
        {
            return;
        }

        IReadOnlyList<string> files;
        try
        {
            files = await _window.PickFilesAsync();
        }
        catch (PickerUnavailableException ex)
        {
            ViewModel.ReportError(_localizer.Format("Common_PickerFailed", ex.Message));
            return;
        }

        await ViewModel.ImportAsync(files);
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();

    private async void OnRefreshInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsPreviewOpen)
        {
            return; // a refresh would replace the list under the open preview
        }

        args.Handled = true;
        await ViewModel.RefreshAsync();
    }

    private void OnCancelImportClick(object sender, RoutedEventArgs e) => ViewModel.CancelImport();

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        await ViewModel.SetSelectionAsync(ItemsList.SelectedItems.OfType<ItemRow>().ToList());

    private async void OnCopyToVaultClick(object sender, RoutedEventArgs e) => await ViewModel.CopySelectedToVaultAsync();

    // ------------------------------------------------------------------ favorites, tags, collections

    private async void OnFavoriteClick(object sender, RoutedEventArgs e) => await ViewModel.ToggleFavoriteAsync();

    private async void OnBulkFavoriteClick(object sender, RoutedEventArgs e) => await ViewModel.SetFavoriteAsync(true);

    private async void OnBulkUnfavoriteClick(object sender, RoutedEventArgs e) => await ViewModel.SetFavoriteAsync(false);

    private async void OnRemoveTagClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid id })
        {
            await ViewModel.RemoveTagAsync(id);
        }
    }

    private async void OnRemoveCollectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: Guid id })
        {
            await ViewModel.RemoveFromCollectionAsync(id);
        }
    }

    private async void OnRemoveFromScopeClick(object sender, RoutedEventArgs e) => await ViewModel.RemoveSelectionFromScopeAsync();

    /// <summary>Builds the tag menu when it opens, so it always lists the current tags.</summary>
    private void OnTagMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        foreach (var tag in ViewModel.AllTags)
        {
            var item = new MenuFlyoutItem
            {
                Text = tag.Name,
                Icon = new FontIcon { Glyph = "", Foreground = new SolidColorBrush(HexColorToBrushConverter.Parse(tag.Color)) },
            };
            var id = tag.Id;
            item.Click += async (_, _) => await ViewModel.AssignTagAsync(id);
            menu.Items.Add(item);
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var create = new MenuFlyoutItem { Text = _localizer.GetString("Library_NewTagMenu"), Icon = new FontIcon { Glyph = "" } };
        create.Click += async (_, _) =>
        {
            var result = await Dialogs.PromptTagAsync(XamlRoot, _localizer, _localizer.GetString("Tags_NewTitle"), _localizer.GetString("Common_Create"));
            if (result is { } r)
            {
                await ViewModel.CreateAndAssignTagAsync(r.Name, r.Color);
            }
        };
        menu.Items.Add(create);
    }

    private void OnCollectionMenuOpening(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        foreach (var option in ViewModel.ManualCollections)
        {
            var item = new MenuFlyoutItem { Text = option.Label, Icon = new FontIcon { Glyph = "" } };
            var id = option.Id!.Value;
            item.Click += async (_, _) => await ViewModel.AddToCollectionAsync(id);
            menu.Items.Add(item);
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var create = new MenuFlyoutItem { Text = _localizer.GetString("Library_NewCollectionMenu"), Icon = new FontIcon { Glyph = "" } };
        create.Click += async (_, _) =>
        {
            var name = await Dialogs.PromptTextAsync(XamlRoot, _localizer,
                _localizer.GetString("Collections_NewTitle"), _localizer.GetString("Collections_NamePlaceholder"), _localizer.GetString("Common_Create"));
            if (name is not null)
            {
                await ViewModel.CreateCollectionAndAddAsync(name);
            }
        };
        menu.Items.Add(create);
    }
}
