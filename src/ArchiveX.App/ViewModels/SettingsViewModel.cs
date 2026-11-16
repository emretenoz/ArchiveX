using System.Diagnostics;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IAppPaths _paths;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly bool _initialized;

    public SettingsViewModel(ISettingsService settings, IAppPaths paths, ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _paths = paths;
        _logger = logger;

        ThemeIndex = (int)settings.Current.Theme;
        LanguageIndex = (int)settings.Current.Language;
        IsRestartRequired = settings.Current.Language != App.StartupLanguage;
        _initialized = true;
    }

    [ObservableProperty]
    public partial int ThemeIndex { get; set; }

    [ObservableProperty]
    public partial int LanguageIndex { get; set; }

    [ObservableProperty]
    public partial bool IsRestartRequired { get; set; }

    [ObservableProperty]
    public partial bool HasSaveError { get; set; }

    public string DataDirectory => _paths.Root;

    public string LogsDirectory => _paths.LogsDirectory;

    partial void OnThemeIndexChanged(int value)
    {
        if (_initialized && Enum.IsDefined((ThemePreference)value))
        {
            _ = SaveAsync(s => s with { Theme = (ThemePreference)value });
        }
    }

    partial void OnLanguageIndexChanged(int value)
    {
        if (_initialized && Enum.IsDefined((LanguagePreference)value))
        {
            var language = (LanguagePreference)value;
            _ = SaveAsync(s => s with { Language = language });
            IsRestartRequired = language != App.StartupLanguage;
        }
    }

    private async Task SaveAsync(Func<AppSettings, AppSettings> update)
    {
        try
        {
            await _settings.UpdateAsync(update);
            HasSaveError = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Saving settings failed");
            HasSaveError = true;
        }
    }

    [RelayCommand]
    private void OpenDataFolder() => OpenFolder(_paths.Root);

    [RelayCommand]
    private void OpenLogsFolder() => OpenFolder(_paths.LogsDirectory);

    private void OpenFolder(string path)
    {
        try
        {
            // Only application-owned directories are opened; the path is passed as a single argument.
            using var process = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogError(ex, "Opening folder {Path} failed", path);
        }
    }
}
