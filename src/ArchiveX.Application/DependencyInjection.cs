using ArchiveX.Application.Settings;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Application;

public static class DependencyInjection
{
    /// <summary>Registers application-layer services. Infrastructure provides the abstractions they use.</summary>
    public static IServiceCollection AddArchiveXApplication(this IServiceCollection services)
    {
        services.AddSingleton<ISettingsService, SettingsService>();
        return services;
    }
}
