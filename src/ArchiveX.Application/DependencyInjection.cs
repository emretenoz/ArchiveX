using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Recovery;
using ArchiveX.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ArchiveX.Application;

public static class DependencyInjection
{
    /// <summary>Registers application-layer services. Infrastructure provides the abstractions they use.</summary>
    public static IServiceCollection AddArchiveXApplication(this IServiceCollection services)
    {
        services.AddSingleton<ISettingsService, SettingsService>();

        // Job engine: handlers are contributed by the other layers (IJobHandler), persistence by Infrastructure.
        services.TryAddSingleton(new JobSchedulerOptions());
        services.AddSingleton<JobScheduler>();
        services.AddSingleton<IJobScheduler>(sp => sp.GetRequiredService<JobScheduler>());
        services.AddSingleton<TemporaryArtifactService>();
        services.AddSingleton<Search.ContentIndexService>();
        services.AddSingleton<Search.ContentIndexCoordinator>();
        services.AddSingleton<Media.MediaAnalysisService>();
        services.AddSingleton<Media.MediaAnalysisCoordinator>();
        services.AddSingleton<Sources.SourceStorageService>();
        services.AddSingleton<Sources.StorageMonitor>();

        // Phase 14: automation engine (rule runs and undo are jobs; triggers follow scans and imports; watcher and schedules)
        services.TryAddSingleton(new Automation.AutomationMonitorOptions());
        services.AddSingleton<Automation.AutomationService>();
        services.AddSingleton<Automation.AutomationCoordinator>();
        services.AddSingleton<Automation.AutomationMonitor>();
        services.AddSingleton<Automation.AutomationRunJobHandler>();
        services.AddSingleton<Automation.AutomationRevertJobHandler>();
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<Automation.AutomationRunJobHandler>());
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<Automation.AutomationRevertJobHandler>());

        // Phase 16: device sync and portability (metadata export/import; the LAN transport and transfers come from Infrastructure)
        services.AddSingleton<Sync.MetadataExportService>();
        services.AddSingleton<Sync.MetadataImportService>();

        // Phase 17: plugin lifecycle, session broker and the two extension points (the host, sandbox and stores come from Infrastructure)
        services.AddSingleton<Plugins.PluginService>();
        services.AddSingleton<Plugins.PluginExportService>();
        services.AddSingleton<Plugins.PluginClassificationJobHandler>();
        services.AddSingleton<IJobHandler>(sp => sp.GetRequiredService<Plugins.PluginClassificationJobHandler>());

        // Phase 19: file operations (planner and service here; the store comes from Infrastructure, the executor, its job handler
        // and the Windows file-system primitives from Storage)
        services.TryAddSingleton(new FileOperations.FileOperationOptions());
        services.AddSingleton<FileOperations.FileOperationPlanner>();
        services.AddSingleton<FileOperations.FileOperationService>();
        services.AddSingleton<FileOperations.IFileOperationService>(sp => sp.GetRequiredService<FileOperations.FileOperationService>());
        return services;
    }

    /// <summary>
    /// Integrity Center, maintenance planning and diagnostics. They read results from every layer (including the
    /// thumbnail cache from Preview), so only a full composition (the app) registers them.
    /// </summary>
    public static IServiceCollection AddArchiveXDiagnostics(this IServiceCollection services)
    {
        services.TryAddSingleton(ApplicationInfo.FromEntryAssembly());
        services.AddSingleton<IntegrityOverviewService>();
        services.AddSingleton<MaintenancePlanner>();
        services.AddSingleton<DiagnosticsService>();
        return services;
    }
}
