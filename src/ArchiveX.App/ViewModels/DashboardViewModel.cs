using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Dashboard numbers come straight from the catalog. When the database is unavailable the tiles
/// stay empty and the reason is shown: ArchiveX never displays estimated or fabricated numbers.
/// </summary>
public sealed partial class DashboardViewModel : ObservableObject
{
    private const string Placeholder = "—";

    private readonly ILibraryDatabase _database;
    private readonly ICatalogStatistics _statistics;
    private readonly ILocalizer _localizer;
    private readonly ILogger<DashboardViewModel> _logger;

    public DashboardViewModel(IAppPaths paths, ILibraryDatabase database, ICatalogStatistics statistics, ILocalizer localizer, ILogger<DashboardViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _database = database;
        _statistics = statistics;
        _localizer = localizer;
        _logger = logger;
        DataDirectory = paths.Root;
        LogsDirectory = paths.LogsDirectory;
        DatabaseFile = paths.DatabaseFile;
    }

    public string DataDirectory { get; }

    public string LogsDirectory { get; }

    public string DatabaseFile { get; }

    public string Version { get; } = AppInfo.Version;

    [ObservableProperty]
    public partial string ItemCount { get; set; } = Placeholder;

    [ObservableProperty]
    public partial string ManagedStorage { get; set; } = Placeholder;

    [ObservableProperty]
    public partial string ReferencedSize { get; set; } = Placeholder;

    [ObservableProperty]
    public partial string CollectionCount { get; set; } = Placeholder;

    [ObservableProperty]
    public partial string SchemaVersion { get; set; } = Placeholder;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsLibraryReady { get; set; }

    [ObservableProperty]
    public partial bool HasError { get; set; }

    [ObservableProperty]
    public partial string ErrorMessage { get; set; } = string.Empty;

    public async Task LoadAsync()
    {
        if (_database.State != DatabaseState.Ready)
        {
            ShowError(_localizer.Format("Dashboard_DatabaseUnavailable", _database.FailureReason ?? string.Empty));
            return;
        }

        IsLoading = true;
        try
        {
            var stats = await _statistics.GetAsync();
            var culture = CultureInfo.CurrentCulture;
            ItemCount = stats.ItemCount.ToString("N0", culture);
            ManagedStorage = ByteSizeFormatter.Format(stats.ManagedStoredBytes, culture);
            ReferencedSize = ByteSizeFormatter.Format(stats.ReferencedBytes, culture);
            CollectionCount = stats.CollectionCount.ToString("N0", culture);
            SchemaVersion = _database.SchemaVersion.ToString(culture);
            IsLibraryReady = true;
            HasError = false;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogError(ex, "Loading dashboard statistics failed");
            ShowError(_localizer.Format("Dashboard_StatisticsFailed", ex.Message));
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ShowError(string message)
    {
        IsLibraryReady = false;
        HasError = true;
        ErrorMessage = message;
    }
}
