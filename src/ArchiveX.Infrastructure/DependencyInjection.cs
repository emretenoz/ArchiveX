using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Settings;
using ArchiveX.Infrastructure.Settings;
using ArchiveX.Infrastructure.Time;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Registers infrastructure implementations bound to the given data locations.</summary>
    public static IServiceCollection AddArchiveXInfrastructure(this IServiceCollection services, IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        services.AddSingleton(paths);
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ISettingsStore, JsonSettingsStore>();
        return services;
    }
}
