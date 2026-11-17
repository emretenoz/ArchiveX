using System.Runtime.InteropServices;
using ArchiveX.App.Navigation;
using ArchiveX.App.Services;
using ArchiveX.App.Views;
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
    private bool _syncingSelection;

    public MainWindow(ThemeService themeService, WindowContext windowContext, ILogger<MainWindow> logger)
    {
        _logger = logger;
        InitializeComponent();
        windowContext.WindowId = AppWindow.Id;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        ResizeForDpi(1320, 860);

        themeService.Attach(this);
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

    private void NavigateTo(string key, NavigationTransitionInfo? transition = null)
    {
        if (!NavigationCatalog.TryGet(key, out var section))
        {
            _logger.LogWarning("Unknown navigation key {Key}", key);
            return;
        }

        var parameter = section.Key;
        if (ContentFrame.CurrentSourcePageType == section.PageType && Equals(CurrentParameter, parameter))
        {
            return;
        }

        CurrentParameter = parameter;
        ContentFrame.Navigate(section.PageType, parameter, transition ?? new EntranceNavigationTransitionInfo());
    }

    private object? CurrentParameter { get; set; }

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        CurrentParameter = e.Parameter is string s && s.Length > 0 ? s : null;
        var section = NavigationCatalog.FindByPage(e.SourcePageType, CurrentParameter);
        if (section is null)
        {
            return;
        }

        // Keep the sidebar selection in sync after back navigation.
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
