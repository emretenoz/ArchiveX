using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Organization;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Settings;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Application.Versioning;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Jobs;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Infrastructure.Settings;
using ArchiveX.Infrastructure.Time;
using ArchiveX.Infrastructure.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Registers infrastructure implementations bound to the given data locations.</summary>
    public static IServiceCollection AddArchiveXInfrastructure(this IServiceCollection services, IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        services.AddSingleton(paths);
        services.AddSingleton(static _ => Application.Security.SystemFolders.FromEnvironment());
        services.AddSingleton<Application.Security.PathProtection>();
        services.AddSingleton<Application.Sources.ExclusionPlanFactory>();
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        services.AddSingleton<Application.Workflows.IWorkflowPresetStore, Workflows.JsonWorkflowPresetStore>(); // Phase 20
        services.AddSingleton<Application.Workflows.WorkflowPresetService>();
        services.AddSingleton<IDataVersionMarkerStore, JsonDataVersionMarkerStore>();
        services.AddSingleton<DataCompatibilityService>();

        // Library database
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<LibraryDatabase>();
        services.AddSingleton<ILibraryDatabase>(sp => sp.GetRequiredService<LibraryDatabase>());
        services.AddSingleton<SqliteExecutor>();

        // Catalog services
        services.AddSingleton<ILibraryCatalog, SqliteLibraryCatalog>();
        services.AddSingleton<SqliteCatalogSearch>();
        services.AddSingleton<ICatalogSearch>(sp => sp.GetRequiredService<SqliteCatalogSearch>());
        services.AddSingleton<ISearchIndexMaintenance>(sp => sp.GetRequiredService<SqliteCatalogSearch>());
        services.AddSingleton<ICatalogStatistics, SqliteCatalogStatistics>();
        services.AddSingleton<ICollectionService, SqliteCollectionService>();
        services.AddSingleton<ITagService, SqliteTagService>();
        services.AddSingleton<IItemMetadataStore, SqliteItemMetadataStore>();
        services.AddSingleton<Application.Search.IContentIndexStore, SqliteContentIndexStore>();
        services.AddSingleton<Application.Media.IMediaCatalog, SqliteMediaCatalog>();
        services.AddSingleton<Application.Search.ISimilarItemsService, SqliteSimilarItemsService>();
        services.AddSingleton<Application.Search.IMatchExplainer, SqliteMatchExplainer>();

        // Hybrid storage persistence
        services.AddSingleton<SqliteSourceService>();
        services.AddSingleton<ISourceService>(sp => sp.GetRequiredService<SqliteSourceService>());
        services.AddSingleton<ISourceCatalog>(sp => sp.GetRequiredService<SqliteSourceService>());
        services.AddSingleton<ISourceStateStore>(sp => sp.GetRequiredService<SqliteSourceService>());
        services.AddSingleton<IStorageInspector, Storage.WindowsStorageInspector>();
        services.AddSingleton<IImportJournal, SqliteImportJournal>();
        services.AddSingleton<IManagedStorageLocation, SqliteManagedStorageLocation>();

        // Reliability: jobs, activity, integrity results, duplicates, database health
        services.AddSingleton<IJobStore, SqliteJobStore>();
        services.AddSingleton<IActivityLog, SqliteActivityLog>();
        services.AddSingleton<IIntegrityStore, SqliteIntegrityStore>();
        services.AddSingleton<IDuplicateCatalog, SqliteDuplicateCatalog>();
        services.AddSingleton<IBackgroundHashingSettings, SqliteBackgroundHashingSettings>(); // Phase 19 (carried over from Phase 6)
        services.AddSingleton<SqliteFileOperationStore>(); // Phase 19: file operation plans and journals (schema 12)
        services.AddSingleton<Application.FileOperations.IFileOperationStore>(sp => sp.GetRequiredService<SqliteFileOperationStore>());
        services.AddSingleton<IDatabaseHealth, DatabaseHealthService>();
        services.AddSingleton<IJobHandler, DatabaseCheckJobHandler>();
        services.AddSingleton<IJobHandler, SearchIndexRebuildJobHandler>();

        // Phase 14: automation (rules, run journal, schedules) and folder watching (hints only)
        services.AddSingleton<Application.Automation.IAutomationStore, SqliteAutomationStore>();
        services.AddSingleton<Application.Automation.IDirectoryWatcherFactory, Storage.FileSystemDirectoryWatcherFactory>();

        // Phase 16: device identity and the catalog side of sync (ADR-119, ADR-121)
        services.AddSingleton<Application.Sync.IDeviceIdentityStore, Sync.DeviceIdentityStore>();
        services.AddSingleton<Application.Sync.ISyncCatalog, SqliteSyncCatalog>();

        // Phase 16: opt-in LAN transport and file transfers (ADR-124…126). Nothing listens until the user starts a receiving session.
        services.AddSingleton<SqliteTransferStore>();
        services.AddSingleton<Sync.Lan.LanSyncService>();
        services.AddSingleton<Application.Sync.ILanSyncService>(sp => sp.GetRequiredService<Sync.Lan.LanSyncService>());
        services.AddSingleton<Application.Sync.ITransferPlanner>(sp => new Sync.Lan.TransferPlanner(
            sp.GetRequiredService<ILibraryCatalog>(), sp.GetRequiredService<IManagedStorageLocation>(), sp.GetRequiredService<SqliteTransferStore>()));

        // Phase 17: plugins (ADR-128…135). Registry outside the catalog; hosts start only when the user runs an enabled plugin.
        services.AddSingleton<Application.Plugins.IPluginCatalog, SqlitePluginCatalog>();
        services.AddSingleton<Application.Plugins.IPluginRegistryStore, Plugins.JsonPluginRegistryStore>();
        if (OperatingSystem.IsWindows())
        {
            AddPluginHost(services);
        }

        return services;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AddPluginHost(IServiceCollection services)
    {
        services.TryAddSingleton(new Plugins.PluginHostOptions());
        services.AddSingleton<Plugins.AppContainerPluginSandbox>();
        services.AddSingleton<Application.Plugins.IPluginSandbox>(static sp => sp.GetRequiredService<Plugins.AppContainerPluginSandbox>());
        services.AddSingleton<Plugins.PluginHostLauncher>();
        services.AddSingleton<Application.Plugins.IPluginHostLauncher>(static sp => sp.GetRequiredService<Plugins.PluginHostLauncher>());
    }
}
