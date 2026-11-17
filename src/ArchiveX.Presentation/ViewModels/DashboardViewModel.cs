using System.Collections.ObjectModel;
using System.Data.Common;
using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Settings;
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

    private readonly IImportJournal _journal;
    private readonly ISourceService _sources;
    private readonly StartupState _startup;
    private readonly AppFacts _app;
    private readonly IJobStore _jobs;
    private readonly ArchiveX.Application.Integrity.IIntegrityStore _integrity;
    private readonly IDatabaseHealth _health;
    private readonly ISettingsService _settings;

    public DashboardViewModel(
        IAppPaths paths,
        ILibraryDatabase database,
        ICatalogStatistics statistics,
        IImportJournal journal,
        ISourceService sources,
        StartupState startup,
        AppFacts app,
        IJobStore jobs,
        ArchiveX.Application.Integrity.IIntegrityStore integrity,
        IDatabaseHealth health,
        ISettingsService settings,
        ILocalizer localizer,
        ILogger<DashboardViewModel> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _database = database;
        _statistics = statistics;
        _journal = journal;
        _sources = sources;
        _startup = startup;
        _app = app;
        _jobs = jobs;
        _integrity = integrity;
        _health = health;
        _settings = settings;
        _localizer = localizer;
        _logger = logger;
        DataDirectory = paths.Root;
        LogsDirectory = paths.LogsDirectory;
        DatabaseFile = paths.DatabaseFile;
    }

    public string DataDirectory { get; }

    public string LogsDirectory { get; }

    public string DatabaseFile { get; }

    public string Version => _app.Version;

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

    public ObservableCollection<InfoLine> RecentImports { get; } = [];

    public ObservableCollection<InfoLine> SourceLines { get; } = [];

    [ObservableProperty]
    public partial bool HasNoImports { get; set; }

    [ObservableProperty]
    public partial bool HasNoSources { get; set; }

    [ObservableProperty]
    public partial bool HasRecoveryNotice { get; set; }

    [ObservableProperty]
    public partial string RecoveryNotice { get; set; } = string.Empty;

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

            RecentImports.Clear();
            foreach (var job in await _journal.GetRecentAsync(5))
            {
                RecentImports.Add(new InfoLine(
                    Path.GetFileName(job.SourcePath),
                    $"{Labels.JobState(job.State, _localizer)} · {job.UpdatedUtc.ToLocalTime().ToString("g", culture)}"));
            }

            // Phase 11: names first (one indexed read), counts afterwards. Counting a source that holds most of a large catalog
            // takes seconds and must not hold back the rest of the page.
            SourceLines.Clear();
            var sources = await _sources.ListSourcesAsync();
            foreach (var source in sources)
            {
                SourceLines.Add(new InfoLine(
                    source.DisplayName,
                    $"{_localizer.GetString("Library_Counting")} · {Labels.Availability(source.Availability, _localizer)}"));
            }

            SourceCountsLoaded = sources.Count == 0 ? Task.CompletedTask : LoadSourceCountsAsync();

            HasNoImports = RecentImports.Count == 0;
            HasNoSources = SourceLines.Count == 0;
            if (_startup.Recovery is { InterruptedJobs: > 0 } recovery)
            {
                RecoveryNotice = _localizer.Format("Dashboard_RecoveryNotice", recovery.InterruptedJobs, recovery.StagingFilesRemoved);
                HasRecoveryNotice = true;
            }

            IsLibraryReady = true;
            await LoadOverviewAsync(stats.ItemCount);
            HasError = false;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException or IOException)
        {
            _logger.LogError(ex, "Loading dashboard statistics failed");
            ShowError(_localizer.Format("Dashboard_StatisticsFailed", ErrorText.Describe(ex, _localizer)));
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
