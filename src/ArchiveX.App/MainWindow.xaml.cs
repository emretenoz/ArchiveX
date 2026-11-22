using System.Runtime.InteropServices;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.Views;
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
    private readonly ILocalizer _localizer;
    private readonly UiaAnnouncer _announcer;
    private bool _leaveConfirmed;
    private bool _syncingSelection;

    public MainWindow(ThemeService themeService, WindowContext windowContext, ShellNavigator navigator, ILocalizer localizer, UiaAnnouncer announcer, ILogger<MainWindow> logger)
    {
        _logger = logger;
        _announcer = announcer;
        _localizer = localizer;
        navigator.Target = key => NavigateTo(key);
        InitializeComponent();
        windowContext.WindowId = AppWindow.Id;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ResizeForDpi(1320, 860);

        themeService.Attach(this);
        announcer.Attach(this);
        RegisterKeyboardShortcuts();

        NavigateTo(NavigationCatalog.Dashboard);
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

    private void OnPageLoaded(object sender, RoutedEventArgs e) => _announcer.WatchInfoBars((FrameworkElement)sender);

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

    private void RegisterKeyboardShortcuts()
    {
        var back = new KeyboardAccelerator { Key = VirtualKey.Left, Modifiers = VirtualKeyModifiers.Menu };
        back.Invoked += (_, e) => e.Handled = TryGoBack();

        var settings = new KeyboardAccelerator { Key = (VirtualKey)0xBC /* comma */, Modifiers = VirtualKeyModifiers.Control };
        settings.Invoked += (_, e) =>
        {
            NavigateTo(NavigationCatalog.Settings);
            e.Handled = true;
        };

        RootGrid.KeyboardAccelerators.Add(back);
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
