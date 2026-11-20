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
