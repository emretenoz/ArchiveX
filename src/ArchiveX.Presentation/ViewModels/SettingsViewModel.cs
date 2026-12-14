using System.Diagnostics;
using ArchiveX.App.Services;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Storage;
using ArchiveX.Application.Versioning;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    private readonly IAppPaths _paths;
    private readonly IManagedStorageLocation _vault;
    private readonly ILibraryDatabase _database;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly bool _initialized;

    /// <summary>Thumbnail cache size choices in megabytes (combo box order).</summary>
    public static readonly int[] CacheSizes = [128, 256, 512, 1024, 2048, 4096, 8192];

    private readonly IThumbnailCache _thumbnailCache;
    private readonly Services.ILocalizer _l;
    private readonly DataCompatibilityService _compatibility;
    private readonly AppFacts _app;
    private readonly StartupState _startup;

    public SettingsViewModel(ISettingsService settings, IAppPaths paths, IManagedStorageLocation vault, ILibraryDatabase database,
        IThumbnailCache thumbnailCache, Services.ILocalizer localizer, DataCompatibilityService compatibility, AppFacts app, StartupState startup, ILogger<SettingsViewModel> logger,
        ContentIndexSettingsViewModel contentIndex, MediaAnalysisSettingsViewModel mediaAnalysis, PowerToolsSettingsViewModel powerTools,
        WorkspacesViewModel workspaces)
    {
        PowerTools = powerTools;
        Workspaces = workspaces;
        _settings = settings;
        _paths = paths;
        _vault = vault;
        _database = database;
        _thumbnailCache = thumbnailCache;
        _l = localizer;
        _compatibility = compatibility;
        _app = app;
        _startup = startup;
        _logger = logger;
        ContentIndex = contentIndex;
        MediaAnalysis = mediaAnalysis;

        ThemeIndex = (int)settings.Current.Theme;
        LanguageIndex = (int)settings.Current.Language;
        var size = Array.IndexOf(CacheSizes, settings.Current.ThumbnailCacheMegabytes);
        CacheSizeIndex = size >= 0 ? size : Array.IndexOf(CacheSizes, AppSettings.DefaultThumbnailCacheMegabytes);
        IsRestartRequired = settings.Current.Language != startup.Language;
        _initialized = true;
    }

    /// <summary>Phase 20: the advanced-features switch and presets.</summary>
    public PowerToolsSettingsViewModel PowerTools { get; }

    /// <summary>Phase 20 completion (ADR-169): workspaces, shown with power tools on.</summary>
    public WorkspacesViewModel Workspaces { get; }

    [ObservableProperty]
    public partial string VaultRoot { get; set; } = "—";

    [ObservableProperty]
    public partial bool CanChangeVault { get; set; }

    [ObservableProperty]
    public partial bool HasVaultError { get; set; }

    [ObservableProperty]
    public partial string VaultError { get; set; } = string.Empty;

    public async Task LoadVaultAsync()
    {
        CanChangeVault = _database.State == DatabaseState.Ready;
        if (CanChangeVault)
        {
            VaultRoot = await _vault.GetRootAsync();
        }
    }

    public void ReportVaultError(string message)
    {
        VaultError = message;
        HasVaultError = true;
    }

    public async Task ChangeVaultAsync(string path)
    {
        try
        {
            await _vault.SetRootAsync(path);
            HasVaultError = false;
        }
        catch (Exception ex) when (ex is CatalogException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Changing the vault location failed");
            VaultError = ErrorText.Describe(ex, _l);
            HasVaultError = true;
        }

        await LoadVaultAsync();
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
            IsRestartRequired = language != _startup.Language;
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

    // ------------------------------------------------------------------ thumbnail cache

    [ObservableProperty]
    public partial int CacheSizeIndex { get; set; }

    [ObservableProperty]
    public partial string CacheUsage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsClearingCache { get; set; }

    public async Task LoadCacheUsageAsync()
    {
        try
        {
            var usage = await _thumbnailCache.GetUsageAsync();
            var c = System.Globalization.CultureInfo.CurrentCulture;
            CacheUsage = _l.Format("Settings_CacheUsage", usage.EntryCount.ToString("N0", c),
                Services.ByteSizeFormatter.Format(usage.TotalBytes, c), Services.ByteSizeFormatter.Format(usage.LimitBytes, c));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CacheUsage = ErrorText.Describe(ex, _l);
        }
    }

    partial void OnCacheSizeIndexChanged(int value)
    {
        if (_initialized && value >= 0 && value < CacheSizes.Length)
        {
            var megabytes = CacheSizes[value];
            _ = ApplyCacheSizeAsync(megabytes);
        }
    }

    private async Task ApplyCacheSizeAsync(int megabytes)
    {
        await SaveAsync(s => s with { ThumbnailCacheMegabytes = megabytes });
        try
        {
            await _thumbnailCache.TrimAsync(); // a smaller limit takes effect immediately
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Thumbnail cache trim failed");
        }

        await LoadCacheUsageAsync();
    }

    /// <summary>Deletes cached thumbnails only (derived data). Files, the vault and the catalog are not touched.</summary>
    public async Task ClearCacheAsync()
    {
        IsClearingCache = true;
        try
        {
            await _thumbnailCache.ClearAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Clearing the thumbnail cache failed");
        }
        finally
        {
            IsClearingCache = false;
        }

        await LoadCacheUsageAsync();
    }

    /// <summary>Phase 12: content indexing (opt-in).</summary>
    public ContentIndexSettingsViewModel ContentIndex { get; }

    public MediaAnalysisSettingsViewModel MediaAnalysis { get; }

    // ---- About (Phase 7) -------------------------------------------------------------------------------------------

    /// <summary>Repository documentation (installation, upgrades, uninstall and data retention).</summary>
    public const string DocumentationUrl = "https://github.com/emretenoz/ArchiveX/blob/main/docs/INSTALLATION.md";

    public string AboutVersion => _app.Version;

    public string AboutBuild => _l.Format("Settings_AboutBuildValue", _app.FileVersion, _app.Configuration,
        _app.Commit ?? _l.GetString("Settings_AboutCommitUnknown"));

    public string AboutRuntime => _app.Runtime;

    public string AboutOperatingSystem => _app.OperatingSystem;

    public string AboutPackage => _app.Package is { } p
        ? _l.Format("Settings_AboutPackaged", p.Version, p.FamilyName, p.SignatureKind)
        : _l.GetString("Settings_AboutUnpackaged");

    public string AboutSchema => _database.State == DatabaseState.Ready
        ? _l.Format("Settings_AboutSchemaValue", _database.SchemaVersion)
        : _l.GetString("Settings_AboutSchemaUnavailable");

    public string AboutDataHistory => _compatibility.LastResult?.Kind switch
    {
        DataCompatibilityKind.NewDataDirectory => _l.GetString("Settings_AboutDataNew"),
        DataCompatibilityKind.SameVersion => _l.GetString("Settings_AboutDataSame"),
        DataCompatibilityKind.Upgrade => _l.Format("Settings_AboutDataUpgrade", _compatibility.LastResult.PreviousVersion ?? "?"),
        DataCompatibilityKind.CompatibleDowngrade => _l.Format("Settings_AboutDataDowngrade", _compatibility.LastResult.PreviousVersion ?? "?"),
        DataCompatibilityKind.BlockedNewerData => _l.Format("Settings_AboutDataBlocked", _compatibility.LastResult.PreviousVersion ?? "?"),
        DataCompatibilityKind.UnknownHistory => _l.GetString("Settings_AboutDataUnknown"),
        _ => "—",
    };

    [RelayCommand]
    private void OpenDocumentation()
    {
        try
        {
            // Fixed https URL to the project's own documentation; nothing user-supplied is started.
            using var process = Process.Start(new ProcessStartInfo(DocumentationUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogError(ex, "Opening the documentation link failed");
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
