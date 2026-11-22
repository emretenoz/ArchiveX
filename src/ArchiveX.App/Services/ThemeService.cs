using ArchiveX.Application.Settings;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ArchiveX.App.Services;

/// <summary>Applies the persisted theme preference to the main window and keeps it in sync.</summary>
public sealed class ThemeService
{
    private readonly ISettingsService _settings;
    private Window? _window;
    private DispatcherQueue? _dispatcher;
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibility = new();

    public ThemeService(ISettingsService settings)
    {
        _settings = settings;
        _settings.Changed += OnSettingsChanged;
        _accessibility.HighContrastChanged += (_, _) => _dispatcher?.TryEnqueue(UpdateCaptionButtons);
    }

    public void Attach(Window window)
    {
        _window = window;
        _dispatcher = window.DispatcherQueue;
        if (window.Content is FrameworkElement root)
        {
            root.ActualThemeChanged += (_, _) => UpdateCaptionButtons();
        }

        Apply(_settings.Current.Theme);
    }

    private void OnSettingsChanged(object? sender, AppSettings settings) =>
        _dispatcher?.TryEnqueue(() => Apply(settings.Theme));

    private void Apply(ThemePreference preference)
    {
        if (_window?.Content is not FrameworkElement root)
        {
            return;
        }

        root.RequestedTheme = preference switch
        {
            ThemePreference.Light => ElementTheme.Light,
            ThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        UpdateCaptionButtons();
    }

    private void UpdateCaptionButtons()
    {
        if (_window?.Content is not FrameworkElement root)
        {
            return;
        }

        // Caption buttons follow the system theme by default; match the app theme instead.
        var titleBar = _window.AppWindow.TitleBar;
        if (_accessibility.HighContrast)
        {
            // Phase 18: in a contrast theme the caption buttons use the system colors (null = system default), never fixed ones.
            titleBar.ButtonBackgroundColor = null;
            titleBar.ButtonInactiveBackgroundColor = null;
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
            return;
        }

        var dark = root.ActualTheme == ElementTheme.Dark;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
        titleBar.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
        titleBar.ButtonHoverBackgroundColor = dark
            ? Windows.UI.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x1A, 0x00, 0x00, 0x00);
        titleBar.ButtonInactiveForegroundColor = dark
            ? Windows.UI.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0x80, 0x00, 0x00, 0x00);
    }
}
