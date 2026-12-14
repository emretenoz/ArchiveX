using System.Runtime.InteropServices;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.ViewModels;
using ArchiveX.App.Views;
using ArchiveX.Application.Settings;
using Microsoft.UI.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.System;

namespace ArchiveX.App;

public sealed partial class MainWindow : Window
{
    private readonly ILogger<MainWindow> _logger;
    private WorkspaceLayout _workspace = WorkspaceLayout.Default;
    private readonly ILocalizer _localizer;
    private readonly UiaAnnouncer _announcer;
    private bool _leaveConfirmed;
    private bool _syncingSelection;

    public MainWindow(ThemeService themeService, WindowContext windowContext, ShellNavigator navigator, ILocalizer localizer, UiaAnnouncer announcer, ILogger<MainWindow> logger,
        ISettingsService settings)
    {
        _logger = logger;
        _announcer = announcer;
        _localizer = localizer;
        navigator.Target = key => NavigateTo(key);
        InitializeComponent();
        windowContext.WindowId = AppWindow.Id;
        RootGrid.Loaded += (_, _) => windowContext.XamlRoot = RootGrid.XamlRoot; // Phase 18: focus comes back after pickers

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ResizeForDpi(1320, 860);

        themeService.Attach(this);
        announcer.Attach(this);
        ApplyTextScale();
        _uiSettings.TextScaleFactorChanged += (_, _) => DispatcherQueue.TryEnqueue(ApplyTextScale);
        RegisterKeyboardShortcuts();

        // Phase 20 completion (ADR-169): a workspace picks the start page and hides pane sections. With power tools off, or with no
        // workspace in use, the layout is the standard one and the window opens on the Dashboard as before.
        _workspace = WorkspaceLayout.Resolve(settings.Current);
        ApplyWorkspace(_workspace);
        settings.Changed += (_, current) => DispatcherQueue.TryEnqueue(() => OnSettingsChanged(current));
        NavigateTo(_workspace.StartPage);
    }

    private void OnSettingsChanged(AppSettings current)
    {
        var next = WorkspaceLayout.Resolve(current);
        if (next.WorkspaceId == _workspace.WorkspaceId && next.HiddenSections.SetEquals(_workspace.HiddenSections) && next.StartPage == _workspace.StartPage)
        {
            return;
        }

        var switched = next.WorkspaceId != _workspace.WorkspaceId;
        _workspace = next;
        ApplyWorkspace(next);
        if (switched && CurrentParameter is not NavigationCatalog.Settings)
        {
            NavigateTo(next.StartPage); // switching from Settings stays in Settings; the new start page is used next time
        }
    }

    /// <summary>Hides the sections the workspace hides. Navigation to a hidden section still works (links, shortcuts); only the pane entry goes.</summary>
    private void ApplyWorkspace(WorkspaceLayout layout)
    {
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.Tag is string key)
            {
                item.Visibility = layout.IsHidden(key) ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingSelection)
        {
            return;
        }

        var key = args.IsSettingsSelected
            ? NavigationCatalog.Settings
            : (args.SelectedItemContainer?.Tag as string);
        if (key is not null)
        {
            NavigateTo(key, args.RecommendedNavigationTransitionInfo);
        }
    }

    /// <summary>
    /// Clicking the already-selected item raises no SelectionChanged; this returns from a scoped view
    /// (one collection or tag) to its section page.
    /// </summary>
    private void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!args.IsSettingsInvoked && args.InvokedItemContainer?.Tag is string key)
        {
            NavigateTo(key, args.RecommendedNavigationTransitionInfo);
        }
    }

    private bool NavigateTo(string key, NavigationTransitionInfo? transition = null)
    {
        if (!NavigationCatalog.TryResolve(key, out var section))
        {
            _logger.LogWarning("Unknown navigation key {Key}", key);
            return false;
        }

        var parameter = section.Key;
        if (ContentFrame.CurrentSourcePageType == section.PageType && Equals(CurrentParameter, parameter))
        {
            return true;
        }

        var previous = CurrentParameter;
        CurrentParameter = parameter;
        if (!ContentFrame.Navigate(section.PageType, parameter, transition is not null && Motion.AnimationsEnabled ? transition : Motion.PageTransition()))
        {
            CurrentParameter = previous; // declined by a page with work in progress (see OnFrameNavigating)
            SyncSelection();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Phase 11: a page with work that leaving would cancel (for example a backup being written) is asked first. Navigation is
    /// cancelled, the confirmation is shown, and the same navigation is repeated when the user agrees.
    /// </summary>
    private async void OnFrameNavigating(object sender, NavigatingCancelEventArgs e)
    {
        _focusWasInPage = IsFocusInside(ContentFrame);
        if (_leaveConfirmed || ContentFrame.Content is not ILeaveGuard { LeaveWarning: { } warning })
        {
            _leaveConfirmed = false;
            return;
        }

        e.Cancel = true;
        var mode = e.NavigationMode;
        var page = e.SourcePageType;
        var parameter = e.Parameter;
        if (!await Dialogs.ConfirmConsequentialAsync(ContentFrame.XamlRoot, _localizer, warning.Title, warning.Text, warning.Leave))
        {
            SyncSelection();
            return;
        }

        _leaveConfirmed = true;
        if (mode == NavigationMode.Back)
        {
            ContentFrame.GoBack();
        }
        else
        {
            CurrentParameter = parameter;
            ContentFrame.Navigate(page, parameter, Motion.PageTransition());
        }
    }

    /// <summary>The mouse "back" button (XButton1) goes back, like in File Explorer.</summary>
    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(RootGrid).Properties.IsXButton1Pressed)
        {
            e.Handled = TryGoBack();
        }
    }

    private object? CurrentParameter { get; set; }

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        CurrentParameter = e.Parameter is string s && s.Length > 0 ? s : null;
        SyncSelection();
        if (e.Content is FrameworkElement page)
        {
            // Phase 18: InfoBars whose message changes while open are announced (ADR-138). Pages load after Navigated.
            page.Loaded -= OnPageLoaded;
            page.Loaded += OnPageLoaded;
        }
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var page = (FrameworkElement)sender;
        _announcer.WatchInfoBars(page);

        // Phase 18 (ADR-136): when focus was inside the old page (a shortcut such as Ctrl+, or Alt+Left, or a link on the page), the
        // focused control is gone and WinUI would put focus on the Back button. Keyboard and screen-reader users continue at the
        // first control of the new page instead. Navigation from the sidebar keeps focus in the sidebar, as before.
        if (_focusWasInPage)
        {
            _focusWasInPage = false;
            if (FocusManager.FindFirstFocusableElement(page) is Control first)
            {
                first.Focus(FocusState.Programmatic);
            }
        }
    }

    private bool _focusWasInPage;

    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    /// <summary>Phase 18: the sidebar grows with the Windows text size (its labels were cut off at 200 %).</summary>
    private void ApplyTextScale()
    {
        try
        {
            NavView.OpenPaneLength = AdaptiveLayout.SidebarWidth(_uiSettings.TextScaleFactor);
        }
        catch (COMException ex)
        {
            _logger.LogDebug(ex, "Text scale factor not available");
        }
    }

    private bool IsFocusInside(DependencyObject container)
    {
        if (RootGrid.XamlRoot is not { } root)
        {
            return false;
        }

        for (var current = FocusManager.GetFocusedElement(root) as DependencyObject; current is not null;
             current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, container))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Keeps the sidebar selection and the window title in step with the page shown (also after back navigation).</summary>
    private void SyncSelection()
    {
        if (ContentFrame.CurrentSourcePageType is not { } pageType || NavigationCatalog.FindByPage(pageType, CurrentParameter) is not { } section)
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            NavView.SelectedItem = section.Key == NavigationCatalog.Settings
                ? NavView.SettingsItem
                : NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => Equals(i.Tag, section.Key));
        }
        finally
        {
            _syncingSelection = false;
        }

        // The taskbar and Alt+Tab show where the window is (section title from the sidebar resources).
        Title = section.Key == NavigationCatalog.Settings
            ? "ArchiveX"
            : _localizer.GetString($"Nav_{section.Key}/Content") + " – ArchiveX";
    }

    private void OnNavBackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => TryGoBack();

    private bool TryGoBack()
    {
        if (!ContentFrame.CanGoBack)
        {
            return false;
        }

        ContentFrame.GoBack();
        return true;
    }

    private long _lastKeyboardBack;

    /// <summary>
    /// Alt+Left reaches both the window's PreviewKeyDown handler and the accelerator; whichever sees a key press first goes back, the
    /// other one within the same press does nothing (one press = one page back, never two).
    /// </summary>
    private bool GoBackOncePerKeyPress()
    {
        var now = Environment.TickCount64;
        if (now - _lastKeyboardBack < 250)
        {
            return true;
        }

        if (!TryGoBack())
        {
            return false;
        }

        _lastKeyboardBack = now;
        return true;
    }

    private void RegisterKeyboardShortcuts()
    {
        var back = new KeyboardAccelerator { Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu };
        back.Invoked += (_, e) => e.Handled = GoBackOncePerKeyPress();

        var settings = new KeyboardAccelerator { Key = (VirtualKey)0xBC /* comma */, Modifiers = VirtualKeyModifiers.Control };
        settings.Invoked += (_, e) =>
        {
            NavigateTo(NavigationCatalog.Settings);
            e.Handled = true;
        };

        RootGrid.KeyboardAccelerators.Add(back);

        // Phase 18: controls that use the arrow keys themselves (RadioButtons in Settings) swallowed Alt+Left before the
        // accelerator saw it. Alt+arrow is never a text-editing or selection key, so the window handles it first.
        RootGrid.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key == VirtualKey.Left && !Dialogs.IsOpen
                && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
                && !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                e.Handled = GoBackOncePerKeyPress();
            }
        }), handledEventsToo: true);
        RootGrid.KeyboardAccelerators.Add(settings);
    }

    private void ResizeForDpi(int width, int height)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0)
        {
            scale = 1;
        }

        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = Math.Min((int)(width * scale), workArea.Width);
        var h = Math.Min((int)(height * scale), workArea.Height);
        AppWindow.MoveAndResize(new RectInt32(
            workArea.X + ((workArea.Width - w) / 2),
            workArea.Y + ((workArea.Height - h) / 2),
            w,
            h));
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
