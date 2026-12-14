using System.ComponentModel;
using System.Numerics;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace ArchiveX.App.Views;

/// <summary>
/// All Files, Managed Archive, Favorites, Recent, and the view of one collection or tag (same page, different scope passed as
/// the navigation parameter). Phase 11: list or grid, context menu, keyboard shortcuts, confirmations with the item count, drag
/// and drop from File Explorer, and state kept across navigation. Decisions live in <see cref="LibraryViewModel"/>; this class
/// only connects them to WinUI (selection, dialogs, clipboard, drag data).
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
        if (!Motion.AnimationsEnabled)
        {
            LibraryContent.ChildrenTransitions?.Clear(); // Phase 18: no reposition motion when Windows animations are off
        }
        Overlay.ViewModel = ViewModel.Preview;
        PageRoot.SizeChanged += (_, e) => UpdateWidthStates(e.NewSize.Width);

        // ListView/GridView mark Enter as handled (item invocation), so listen to handled key events too.
        ItemsList.AddHandler(KeyDownEvent, new KeyEventHandler(OnItemsKeyDown), handledEventsToo: true);
        ItemsGrid.AddHandler(KeyDownEvent, new KeyEventHandler(OnItemsKeyDown), handledEventsToo: true);
        Overlay.CloseRequested += async (_, _) => await ClosePreviewAsync();
        Overlay.NavigateRequested += async (_, delta) => await NavigatePreviewAsync(delta);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Snippet.CollectionChanged += (_, _) => RenderSnippet();
    }

    public LibraryViewModel ViewModel { get; }

    private bool IsPreviewOpen => Overlay.Visibility == Visibility.Visible;

    /// <summary>The control that shows the items now (list or grid share one collection and one selection).</summary>
    private ListViewBase ActiveList => ViewModel.IsGridView ? ItemsGrid : ItemsList;

    private ItemRow? _previewRow;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.SelectionRestoreRequested -= OnSelectionRestoreRequested;
        ViewModel.SelectionRestoreRequested += OnSelectionRestoreRequested;
        var scope = LibraryScope.FromParameter(e.Parameter as string);
        // Phase 20 (ADR-154): power tools appear only when advanced features are on; otherwise this page is exactly as before.
        BulkRenameButton.Visibility = RenameButton.Visibility = BulkWorkflowButton.Visibility = ViewModel.ShowPowerTools ? Visibility.Visible : Visibility.Collapsed;
        await ViewModel.InitializeAsync(scope);

        // Back to where the list was (bounded: at most a few pages are loaded to find it).
        if (await ViewModel.FindScrollAnchorAsync() is { } anchor)
        {
            ActiveList.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
        }

        // Opt-in measurement tool only (ARCHIVEX_FRAME_PROBE): times frames while the list and the grid scroll.
        if (FrameTimeProbe.IsEnabled)
        {
            await FrameTimeProbe.RunOnceAsync(ItemsList, ItemsGrid, grid => ViewModel.IsGridView = grid, () => ViewModel.Items.Count, ViewModel.CountText,
                async text =>
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var shown = new TaskCompletionSource();
                    void OnChanged(object? s, System.ComponentModel.PropertyChangedEventArgs a)
                    {
                        if (a.PropertyName == nameof(LibraryViewModel.IsLoadingList) && !ViewModel.IsLoadingList)
                        {
                            shown.TrySetResult();
                        }
                    }

                    ViewModel.PropertyChanged += OnChanged;
                    ViewModel.SearchText = text;
                    var search = ViewModel.SearchNowAsync();
                    await shown.Task;
                    var ms = watch.Elapsed.TotalMilliseconds;
                    ViewModel.PropertyChanged -= OnChanged;
                    await search;
                    return ms;
                });
        }
    }

    protected override async void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.SaveViewState(FirstVisibleRow()?.Id);
        ViewModel.SelectionRestoreRequested -= OnSelectionRestoreRequested;
        if (IsPreviewOpen)
        {
            await ClosePreviewAsync(); // releases the session's file handle
        }
    }

    private ItemRow? FirstVisibleRow()
    {
        var index = ActiveList.ItemsPanelRoot switch
        {
            ItemsStackPanel stack => stack.FirstVisibleIndex,
            ItemsWrapGrid wrap => wrap.FirstVisibleIndex,
            _ => -1,
        };
        return index >= 0 && index < ViewModel.Items.Count ? ViewModel.Items[index] : null;
    }

    /// <summary>Switching list and grid keeps the selection and the position.</summary>
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LibraryViewModel.IsGridView))
        {
            return;
        }

        var from = ViewModel.IsGridView ? (ListViewBase)ItemsList : ItemsGrid;
        var to = ActiveList;
        var selected = from.SelectedItems.OfType<ItemRow>().ToList();
        var anchor = selected.FirstOrDefault();
        to.SelectedItems.Clear();
        foreach (var row in selected)
        {
            to.SelectedItems.Add(row);
        }

        from.SelectedItems.Clear();
        if (anchor is not null)
        {
            to.ScrollIntoView(anchor);
        }
    }

    // ------------------------------------------------------------------ selection

    /// <summary>After a refresh (or as later pages load), re-selects the rows that were selected before and are still listed.</summary>
    private void OnSelectionRestoreRequested(object? sender, IReadOnlyList<ItemRow> rows)
    {
        foreach (var row in rows)
        {
            ActiveList.SelectedItems.Add(row);
        }
    }

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, ActiveList))
        {
            return; // the hidden control is being cleared after a list/grid switch
        }

        await ViewModel.SetSelectionAsync(ActiveList.SelectedItems.OfType<ItemRow>().ToList());
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => ActiveList.SelectAll();

    private void OnClearSelectionClick(object sender, RoutedEventArgs e) => ClearSelection();

    private void ClearSelection()
    {
        ViewModel.ForgetSelection();
        ActiveList.SelectedItems.Clear();
    }

    private void OnEscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsPreviewOpen || ActiveList.SelectedItems.Count == 0)
        {
            return;
        }

        args.Handled = true;
        ClearSelection();
    }

    // ------------------------------------------------------------------ thumbnails and preview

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

        var size = ReferenceEquals(sender, ItemsGrid) ? 140 : 44;
        var width = (int)Math.Ceiling(size * (XamlRoot?.RasterizationScale ?? 1.0));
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
        if (e.Key == VirtualKey.Enter && ActiveList.SelectedItems.Count == 1 && ActiveList.SelectedItem is ItemRow row)
        {
            e.Handled = true;
            await OpenPreviewAsync(row);
        }
    }

    private async void OnPreviewClick(object sender, RoutedEventArgs e)
    {
        if (ActiveList.SelectedItems.Count == 1 && ActiveList.SelectedItem is ItemRow row)
        {
            await OpenPreviewAsync(row);
        }
    }

    private async void OnOpenExternallyClick(object sender, RoutedEventArgs e) => await OpenExternallyAsync();

    private async Task OpenExternallyAsync()
    {
        if (ActiveList.SelectedItem is not ItemRow row)
        {
            return;
        }

        try
        {
            // The launch policy (Phase 9) decides again on the exact path handed to Windows.
            await App.Services.GetRequiredService<ExternalOpen>().OpenAsync(row.Id, ViewModel.SelectedExtension);
        }
        catch (Exception ex) when (ex is ArchiveX.Application.Preview.PreviewException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ViewModel.ReportError(_localizer.Format("Preview_OpenExternallyFailed", ErrorText.Describe(ex, _localizer)));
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

        var items = ViewModel.Items;
        var index = items.IndexOf(_previewRow) + delta;
        if (!await items.EnsureLoadedAsync(index) || !ReferenceEquals(items, ViewModel.Items))
        {
            return; // end of the list, or the list was replaced meanwhile
        }

        var row = items[index];
        ActiveList.SelectedItems.Clear();
        ActiveList.SelectedItem = row;
        ActiveList.ScrollIntoView(row);
        await OpenPreviewAsync(row);
    }

    private async Task ClosePreviewAsync()
    {
        Overlay.StopMedia();
        await ViewModel.Preview.CloseAsync();
        Overlay.Visibility = Visibility.Collapsed;
        LibraryContent.IsHitTestVisible = true;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(LibraryContent, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content);
        if (_previewRow is not null && ActiveList.ContainerFromItem(_previewRow) is SelectorItem container)
        {
            container.Focus(FocusState.Keyboard);
        }
        else
        {
            ActiveList.Focus(FocusState.Programmatic);
        }
    }

    private static readonly Windows.UI.ViewManagement.UISettings TextSettings = new();

    /// <summary>Phase 18: details pane and toolbar follow the page width and the Windows text size (AdaptiveLayout.LibraryLayout).</summary>
    private void UpdateWidthStates(double pageWidth)
    {
        double scale;
        try
        {
            scale = TextSettings.TextScaleFactor;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            scale = 1;
        }

        var (showDetails, compactToolbar) = AdaptiveLayout.LibraryLayout(pageWidth, scale);
        VisualStateManager.GoToState(this, showDetails ? "Wide" : "Narrow", false);
        VisualStateManager.GoToState(this, compactToolbar ? "CompactToolbar" : "FullToolbar", false);
    }

    /// <summary>Fade and slide the filter panel in and out (WinUI Visibility changes have no transition of their own).</summary>
    private void AttachFilterPanelAnimations()
    {
        // Restrained motion, and none at all when Windows animations are turned off.
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            return;
        }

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

    // Phase 12: advanced conditions (Enter applies at once, Esc clears) and similar files.
    private async void OnAdvancedKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            await ViewModel.ApplyAdvancedNowAsync();
        }
        else if (e.Key == Windows.System.VirtualKey.Escape && ViewModel.AdvancedText.Length > 0)
        {
            e.Handled = true;
            ViewModel.ClearAdvanced();
        }
    }

    private async void OnFindSimilarClick(object sender, RoutedEventArgs e) => await ViewModel.FindSimilarAsync();

    private void OnCancelSimilarClick(object sender, RoutedEventArgs e) => ViewModel.CancelFindSimilar();

    /// <summary>The excerpt as one wrapping text: matched words bold (display only; the parts come from the view model).</summary>
    private void RenderSnippet()
    {
        SnippetText.Inlines.Clear();
        foreach (var part in ViewModel.Snippet)
        {
            SnippetText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = part.Text, FontWeight = Services.Ui.Bold(part.IsMatch) });
        }
    }

    private void OnEmptyClearClick(object sender, RoutedEventArgs e) => ViewModel.ClearSearchAndFilters();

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
        if (IsPreviewOpen || Dialogs.IsOpen)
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
        if (IsPreviewOpen || Dialogs.IsOpen)
        {
            return; // a refresh would replace the list under the open preview
        }

        args.Handled = true;
        await ViewModel.RefreshAsync();
    }

    private void OnCancelImportClick(object sender, RoutedEventArgs e) => ViewModel.CancelImport();

    private async void OnCopyToVaultClick(object sender, RoutedEventArgs e) => await ViewModel.CopySelectedToVaultAsync();

    private async void OnCopyInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ActiveList.SelectedItems.Count == 0)
        {
            return;
        }

        args.Handled = true;
        await CopyAsync();
    }

    private async Task CopyAsync()
    {
        if (await ViewModel.GetCopyTextAsync() is not { } text)
        {
            return;
        }

        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            ViewModel.ReportError(ErrorText.Describe(ex, _localizer));
        }
    }

    private async void OnDeleteInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Delete removes items from the manual collection being viewed (confirmed). Elsewhere it does nothing: ArchiveX has
        // no "delete file" action, and removing items from the library is not a keyboard shortcut.
        if (!ViewModel.IsCollectionScope || !ViewModel.HasSelection || Dialogs.IsOpen)
        {
            return;
        }

        args.Handled = true;
        await RemoveFromScopeAsync(alwaysConfirm: true);
    }

    // ------------------------------------------------------------------ edit details

    private async void OnEditDetailsClick(object sender, RoutedEventArgs e) => await EditDetailsAsync();

    private async void OnEditInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.HasSingleSelection || Dialogs.IsOpen)
        {
            return;
        }

        args.Handled = true;
        await EditDetailsAsync();
    }

    private async Task EditDetailsAsync()
    {
        if (await ViewModel.GetEditableDetailsAsync() is not { } current)
        {
            return;
        }

        var name = new TextBox { Header = _localizer.GetString("EditDetails_NameHeader"), Text = current.Name, MaxLength = 255, MinWidth = 380 };
        var hint = new TextBlock { Text = _localizer.GetString("EditDetails_NameHint"), Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CardLabelStyle"], TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
        var description = new TextBox
        {
            Header = _localizer.GetString("EditDetails_DescriptionHeader"),
            Text = current.Description,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 4000,
            Height = 120,
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(name);
        panel.Children.Add(hint);
        panel.Children.Add(description);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = _localizer.GetString("EditDetails_Title"),
            Content = panel,
            PrimaryButtonText = _localizer.GetString("Common_Save"),
            CloseButtonText = _localizer.GetString("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            await ViewModel.SaveDetailsAsync(name.Text, description.Text);
        }
    }

    // ------------------------------------------------------------------ context menu

    /// <summary>
    /// Right click, Shift+F10 or the menu key: a menu built from what the selection allows. Actions that cannot run are
    /// disabled, not hidden; each still checks again when it runs (launch policy, path checks).
    /// </summary>
    private async void OnItemsContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        args.Handled = true;
        var list = (ListViewBase)sender;
        if ((args.OriginalSource as FrameworkElement)?.DataContext is ItemRow row && !list.SelectedItems.Contains(row))
        {
            list.SelectedItems.Clear();
            list.SelectedItem = row;
        }

        if (list.SelectedItems.Count == 0)
        {
            return;
        }

        await ViewModel.SetSelectionAsync(list.SelectedItems.OfType<ItemRow>().ToList()); // capabilities of exactly this selection
        var single = ViewModel.HasSingleSelection;
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Menu_Preview", "", single, async () => { if (ActiveList.SelectedItem is ItemRow r) { await OpenPreviewAsync(r); } }, "Enter"));
        menu.Items.Add(Item("Menu_OpenExternally", "", single && ViewModel.Details.CanOpenExternally, OpenExternallyAsync));
        menu.Items.Add(Item("Menu_ShowInFolder", "", ViewModel.CanShowInFolder, () =>
        {
            if (ViewModel.SelectedFolderTarget is { } path)
            {
                App.Services.GetRequiredService<ExternalOpen>().ShowInFolder(path);
            }

            return Task.CompletedTask;
        }));
        menu.Items.Add(Item("Menu_CopyPath", "", true, CopyAsync, "Ctrl+C"));
        menu.Items.Add(Item("Menu_EditDetails", "", single, EditDetailsAsync, "F2"));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(single
            ? Item(ViewModel.SelectedIsFavorite ? "Menu_Unfavorite" : "Menu_Favorite", "", true, () => ViewModel.ToggleFavoriteAsync())
            : Item("Menu_Favorite", "", true, () => SetFavoriteAsync(true)));
        if (!single)
        {
            menu.Items.Add(Item("Menu_Unfavorite", "", true, () => SetFavoriteAsync(false)));
        }

        var tags = new MenuFlyoutSubItem { Text = _localizer.GetString("Menu_AddTag"), Icon = new FontIcon { Glyph = "" } };
        FillTagMenu(tags.Items);
        menu.Items.Add(tags);
        var collections = new MenuFlyoutSubItem { Text = _localizer.GetString("Menu_AddToCollection"), Icon = new FontIcon { Glyph = "" } };
        FillCollectionMenu(collections.Items);
        menu.Items.Add(collections);
        if (ViewModel.IsCollectionScope)
        {
            menu.Items.Add(Item("Menu_RemoveFromCollection", "", true, () => RemoveFromScopeAsync(alwaysConfirm: false), "Delete"));
        }

        // Phase 19: copy, move and compare — always through a reviewed plan (nothing changes before the preview is approved).
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Menu_CopyTo", "\uE8C8", true, () => PlanTransferAsync(Domain.FileOperations.FileOperationKind.Copy)));
        menu.Items.Add(Item("Menu_MoveTo", "\uE8DE", true, () => PlanTransferAsync(Domain.FileOperations.FileOperationKind.Move)));
        menu.Items.Add(Item("Menu_Compare", "\uE8A9", ViewModel.SelectedItemIds.Count == 2, CompareAsync));
        if (ViewModel.ShowPowerTools)
        {
            menu.Items.Add(Item("Menu_RenameFiles", "\uE8AC", true, RenameFilesAsync, "Shift+F2")); // Phase 20
            menu.Items.Add(Item("Menu_RunWorkflow", "\uE9D5", true, RunWorkflowAsync)); // Phase 20 completion (ADR-168)
        }
        if (single && ViewModel.CanCopyToVault)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Item("Menu_CopyToVault", "", !ViewModel.IsImporting, () => ViewModel.CopySelectedToVaultAsync()));
        }

        if (args.TryGetPosition(sender, out var point))
        {
            menu.ShowAt(sender, new FlyoutShowOptions { Position = point });
        }
        else
        {
            menu.ShowAt(ActiveList.ContainerFromItem(ActiveList.SelectedItem) as FrameworkElement ?? (FrameworkElement)sender);
        }
    }

    // ------------------------------------------------------------------ Phase 19: file operations

    private async Task PlanTransferAsync(Domain.FileOperations.FileOperationKind kind)
    {
        var ids = ViewModel.SelectedItemIds.ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        string? folder;
        var policy = Domain.FileOperations.ConflictPolicy.Skip;
        if (!ViewModel.ShowPowerTools)
        {
            folder = await App.Services.GetRequiredService<WindowContext>().PickFolderAsync(); // as before Phase 20 completion
        }
        else
        {
            // ADR-167: with power tools on, a copy or move preset can fill in the destination, and a picked folder can be saved as one.
            var presets = App.Services.GetRequiredService<TransferPresetsViewModel>();
            await presets.LoadAsync(kind);
            if (await FileOperationDialogs.ChooseTransferDestinationAsync(XamlRoot, _localizer, presets) is not { } choice)
            {
                return;
            }

            if (choice.Preset is { } row)
            {
                if (presets.Use(row) is not { } destination)
                {
                    await Dialogs.ShowErrorAsync(XamlRoot, _localizer, presets.Message);
                    return;
                }

                (folder, policy) = (destination.Folder, destination.Policy);
            }
            else
            {
                folder = await App.Services.GetRequiredService<WindowContext>().PickFolderAsync();
                if (folder is not null && choice.SaveName is { } name && !await presets.SaveAsync(name, folder, policy))
                {
                    await Dialogs.ShowErrorAsync(XamlRoot, _localizer, presets.Message); // the operation itself still goes on to its preview
                }
            }
        }

        if (folder is null)
        {
            return;
        }

        var launcher = App.Services.GetRequiredService<FileOperationLauncher>();
        var attempt = await launcher.PlanTransferAsync(kind, ids, folder, policy);
        if (await FileOperationDialogs.ReviewAndApproveAsync(XamlRoot, _localizer, launcher, attempt) is { } result)
        {
            ViewModel.ReportFileOperation(result.Started, result.Message);
        }
    }

    // ------------------------------------------------------------------ Phase 20: bulk rename

    /// <summary>Naming rules → preview → approval, through the Phase 19 planner and journal. Nothing changes before the approval.</summary>
    private async Task RenameFilesAsync()
    {
        var ids = ViewModel.SelectedItemIds.ToArray();
        if (ids.Length == 0 || !ViewModel.ShowPowerTools || Dialogs.IsOpen)
        {
            return;
        }

        var rename = App.Services.GetRequiredService<RenameDialogViewModel>();
        if (ActiveList.SelectedItem is ItemRow first)
        {
            rename.SampleFileName = first.Name;
        }

        if (!await FileOperationDialogs.ShowRenameAsync(XamlRoot, _localizer, rename))
        {
            return;
        }

        var launcher = App.Services.GetRequiredService<FileOperationLauncher>();
        var attempt = await launcher.PlanRenameAsync(ids, rename.BuildSpec(), rename.Policy);
        if (await FileOperationDialogs.ReviewAndApproveAsync(XamlRoot, _localizer, launcher, attempt) is { } result)
        {
            ViewModel.ReportFileOperation(result.Started, result.Message);
        }
    }

    private async void OnRenameFilesClick(object sender, RoutedEventArgs e) => await RenameFilesAsync();

    // ------------------------------------------------------------------ Phase 20 completion: multi-step workflows (ADR-168)

    /// <summary>
    /// Runs a workflow on the selected items: each step is planned after the previous one finished, shown in its own preview and approved
    /// there. Cancelling a preview ends the workflow; a step that does not finish completely stops it.
    /// </summary>
    private async Task RunWorkflowAsync()
    {
        var ids = ViewModel.SelectedItemIds.ToArray();
        if (ids.Length == 0 || !ViewModel.ShowPowerTools || Dialogs.IsOpen)
        {
            return;
        }

        var workflows = App.Services.GetRequiredService<WorkflowsViewModel>();
        await workflows.LoadAsync();
        if (await FileOperationDialogs.ChooseWorkflowAsync(XamlRoot, _localizer, workflows) is not { } chosen)
        {
            return;
        }

        var runner = App.Services.GetRequiredService<WorkflowRunner>();
        var result = await runner.RunAsync(chosen.Preset, ids, async (step, preview) =>
            await FileOperationDialogs.ShowPreviewAsync(XamlRoot, _localizer, preview, step.Heading) switch
            {
                PreviewChoice.Approve => WorkflowReviewChoice.Approve,
                PreviewChoice.KeepBoth => WorkflowReviewChoice.KeepBoth,
                _ => WorkflowReviewChoice.Cancel,
            });
        ViewModel.ReportFileOperation(result.Outcome is WorkflowOutcome.Finished or WorkflowOutcome.Cancelled, result.Message);
    }

    private async void OnRunWorkflowClick(object sender, RoutedEventArgs e) => await RunWorkflowAsync();

    private async void OnRenameFilesInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.ShowPowerTools || ActiveList.SelectedItems.Count == 0 || Dialogs.IsOpen)
        {
            return; // without power tools Shift+F2 does what it did before: nothing
        }

        args.Handled = true;
        await RenameFilesAsync();
    }

    private async void OnCopyToClick(object sender, RoutedEventArgs e) => await PlanTransferAsync(Domain.FileOperations.FileOperationKind.Copy);

    private async void OnMoveToClick(object sender, RoutedEventArgs e) => await PlanTransferAsync(Domain.FileOperations.FileOperationKind.Move);

    private async void OnCompareClick(object sender, RoutedEventArgs e) => await CompareAsync();

    private async Task CompareAsync()
    {
        if (ViewModel.SelectedItemIds is not [var first, var second])
        {
            return;
        }

        var launcher = App.Services.GetRequiredService<FileOperationLauncher>();
        if (await launcher.CompareAsync(first, second) is { } comparison)
        {
            await FileOperationDialogs.ShowComparisonAsync(XamlRoot, _localizer, comparison.Rows, comparison.Verdict);
        }
        else
        {
            await Dialogs.ShowErrorAsync(XamlRoot, _localizer, _localizer.GetString("FileOp_CompareFailed"));
        }
    }

    private MenuFlyoutItem Item(string key, string glyph, bool enabled, Func<Task> action, string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = _localizer.GetString(key), Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut; // shown only for shortcuts that really work in the list
        }

        item.Click += async (_, _) => await action();
        return item;
    }

    // ------------------------------------------------------------------ favorites, tags, collections (batch actions confirm the count)

    private async Task<bool> ConfirmBatchAsync(BatchAction action, string? target = null)
    {
        if (ViewModel.DescribeBatch(action, target) is not { } confirmation)
        {
            return true; // one item: immediate and visible in place
        }

        return await Dialogs.ConfirmAsync(XamlRoot, _localizer, confirmation.Title, confirmation.Text, confirmation.Primary);
    }

    private async Task SetFavoriteAsync(bool favorite)
    {
        if (await ConfirmBatchAsync(favorite ? BatchAction.Favorite : BatchAction.Unfavorite))
        {
            await ViewModel.SetFavoriteAsync(favorite);
        }
    }

    private async void OnFavoriteClick(object sender, RoutedEventArgs e) => await ViewModel.ToggleFavoriteAsync();

    private async void OnBulkFavoriteClick(object sender, RoutedEventArgs e) => await SetFavoriteAsync(true);

    private async void OnBulkUnfavoriteClick(object sender, RoutedEventArgs e) => await SetFavoriteAsync(false);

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

    private async void OnRemoveFromScopeClick(object sender, RoutedEventArgs e) => await RemoveFromScopeAsync(alwaysConfirm: false);

    private async Task RemoveFromScopeAsync(bool alwaysConfirm)
    {
        var confirmation = ViewModel.DescribeBatch(BatchAction.RemoveFromCollection, ViewModel.ScopeName);
        if (confirmation is null && alwaysConfirm)
        {
            // A single item removed by the Delete key is confirmed too: a key press is easier to make by accident than a click.
            confirmation = new BatchConfirmation(_localizer.Format("Batch_RemoveOneTitle", ViewModel.SelectedName, ViewModel.ScopeName),
                _localizer.GetString("Batch_RemoveFromCollectionText"), _localizer.GetString("Batch_RemoveFromCollectionPrimary"), true);
        }

        if (confirmation is null || await Dialogs.ConfirmAsync(XamlRoot, _localizer, confirmation.Title, confirmation.Text, confirmation.Primary))
        {
            await ViewModel.RemoveSelectionFromScopeAsync();
        }
    }

    /// <summary>Builds the tag menu when it opens, so it always lists the current tags.</summary>
    private void OnTagMenuOpening(object sender, object e) => FillTagMenu(((MenuFlyout)sender).Items);

    private void FillTagMenu(IList<MenuFlyoutItemBase> items)
    {
        items.Clear();
        foreach (var tag in ViewModel.AllTags)
        {
            var item = new MenuFlyoutItem
            {
                Text = ArchiveX.Domain.Search.UntrustedText.ForDisplay(tag.Name),
                Icon = new FontIcon { Glyph = "", Foreground = new SolidColorBrush(HexColorToBrushConverter.Parse(tag.Color)) },
            };
            var id = tag.Id;
            var name = tag.Name;
            item.Click += async (_, _) =>
            {
                if (await ConfirmBatchAsync(BatchAction.AddTag, name))
                {
                    await ViewModel.AssignTagAsync(id);
                }
            };
            items.Add(item);
        }

        if (items.Count > 0)
        {
            items.Add(new MenuFlyoutSeparator());
        }

        var create = new MenuFlyoutItem { Text = _localizer.GetString("Library_NewTagMenu"), Icon = new FontIcon { Glyph = "" } };
        create.Click += async (_, _) =>
        {
            var result = await Dialogs.PromptTagAsync(XamlRoot, _localizer, _localizer.GetString("Tags_NewTitle"), _localizer.GetString("Common_Create"));
            if (result is { } r && await ConfirmBatchAsync(BatchAction.AddTag, r.Name))
            {
                await ViewModel.CreateAndAssignTagAsync(r.Name, r.Color);
            }
        };
        items.Add(create);
    }

    private void OnCollectionMenuOpening(object sender, object e) => FillCollectionMenu(((MenuFlyout)sender).Items);

    private void FillCollectionMenu(IList<MenuFlyoutItemBase> items)
    {
        items.Clear();
        foreach (var option in ViewModel.ManualCollections)
        {
            var item = new MenuFlyoutItem { Text = option.Label, Icon = new FontIcon { Glyph = "" } };
            var id = option.Id!.Value;
            var name = option.Label.Trim();
            item.Click += async (_, _) =>
            {
                if (await ConfirmBatchAsync(BatchAction.AddToCollection, name))
                {
                    await ViewModel.AddToCollectionAsync(id);
                }
            };
            items.Add(item);
        }

        if (items.Count > 0)
        {
            items.Add(new MenuFlyoutSeparator());
        }

        var create = new MenuFlyoutItem { Text = _localizer.GetString("Library_NewCollectionMenu"), Icon = new FontIcon { Glyph = "" } };
        create.Click += async (_, _) =>
        {
            var name = await Dialogs.PromptTextAsync(XamlRoot, _localizer,
                _localizer.GetString("Collections_NewTitle"), _localizer.GetString("Collections_NamePlaceholder"), _localizer.GetString("Common_Create"));
            if (name is not null && await ConfirmBatchAsync(BatchAction.AddToCollection, name))
            {
                await ViewModel.CreateCollectionAndAddAsync(name);
            }
        };
        items.Add(create);
    }

    // ------------------------------------------------------------------ drag and drop from File Explorer

    private bool CanAcceptDrop(DragEventArgs e) =>
        !IsPreviewOpen && !ViewModel.IsImporting && !Dialogs.IsOpen && e.DataView.Contains(StandardDataFormats.StorageItems);

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!CanAcceptDrop(e))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            DropHint.Visibility = Visibility.Collapsed;
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy; // never Move: the originals stay where they are
        e.DragUIOverride.Caption = _localizer.GetString("Drop_Caption");
        e.DragUIOverride.IsCaptionVisible = true;
        DropHint.Visibility = Visibility.Visible;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (!CanAcceptDrop(e))
        {
            return;
        }

        IReadOnlyList<string> paths;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or IOException)
        {
            ViewModel.ReportError(ErrorText.Describe(ex, _localizer));
            return;
        }
        finally
        {
            deferral.Complete();
        }

        // Everything below goes through the validated services: the import job (copies, verifies, never changes originals)
        // and the source service (path checks, Phase 9). The planner only sorts the paths.
        var plan = await LibraryViewModel.PlanDropAsync(paths);
        if (plan.IsEmpty)
        {
            ViewModel.ReportUnusableDrop(plan);
            return;
        }

        if (ViewModel.DescribeDropFolders(plan) is { } folders
            && await Dialogs.ConfirmAsync(XamlRoot, _localizer, folders.Title, folders.Text, folders.Primary))
        {
            await ViewModel.RegisterFoldersAsync(plan.Folders);
        }

        if (ViewModel.DescribeDropImport(plan) is { } import
            && await Dialogs.ConfirmAsync(XamlRoot, _localizer, import.Title, import.Text, import.Primary))
        {
            await ViewModel.ImportAsync(plan.Files);
        }
    }

    // ------------------------------------------------------------------ drag items onto a collection

    /// <summary>
    /// A drag of library items carries only this session's token and item ids (never paths), so Explorer and other apps
    /// cannot receive or forge it. While it runs, the manual collections are shown as drop targets.
    /// </summary>
    private void OnItemsDragStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (IsPreviewOpen || ViewModel.BeginItemDrag(e.Items.OfType<ItemRow>().ToList()) is not { } payload)
        {
            e.Cancel = true;
            return;
        }

        e.Data.SetData(ItemDragPayload.Format, payload);
        e.Data.RequestedOperation = DataPackageOperation.Link; // membership in a list; nothing is copied or moved
        var targets = ViewModel.ManualCollections;
        CollectionDropTargets.ItemsSource = targets;
        CollectionDropEmpty.Visibility = targets.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CollectionDropPanel.Visibility = Visibility.Visible;
    }

    private void OnItemsDragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) =>
        CollectionDropPanel.Visibility = Visibility.Collapsed;

    private void OnCollectionTargetDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(ItemDragPayload.Format) || sender is not Border { Tag: Guid } target)
        {
            e.AcceptedOperation = DataPackageOperation.None; // files from Explorer are imported on the page, not here
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Link;
        e.DragUIOverride.Caption = _localizer.Format("CollectionDrop_Caption", (target.DataContext as FilterOption)?.Label.Trim() ?? string.Empty);
        e.DragUIOverride.IsCaptionVisible = true;
        target.BorderBrush = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["AccentFillColorDefaultBrush"];
        e.Handled = true;
    }

    private void OnCollectionTargetDragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border target)
        {
            target.BorderBrush = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["CardStrokeColorDefaultBrush"];
        }
    }

    private async void OnCollectionTargetDrop(object sender, DragEventArgs e)
    {
        OnCollectionTargetDragLeave(sender, e);
        CollectionDropPanel.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (sender is not Border { Tag: Guid collectionId } || !e.DataView.Contains(ItemDragPayload.Format))
        {
            return;
        }

        string? payload;
        var deferral = e.GetDeferral();
        try
        {
            payload = await e.DataView.GetDataAsync(ItemDragPayload.Format) as string;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            ViewModel.ReportError(ErrorText.Describe(ex, _localizer));
            return;
        }
        finally
        {
            deferral.Complete();
        }

        // The view model re-checks everything: payload from this session, target still a manual collection, items still there.
        if (await ViewModel.PlanCollectionDropAsync(collectionId, payload) is not { } plan)
        {
            return;
        }

        if (ViewModel.DescribeCollectionDrop(plan) is { } confirmation
            && !await Dialogs.ConfirmAsync(XamlRoot, _localizer, confirmation.Title, confirmation.Text, confirmation.Primary))
        {
            return;
        }

        await ViewModel.DropOnCollectionAsync(plan);
    }
}
