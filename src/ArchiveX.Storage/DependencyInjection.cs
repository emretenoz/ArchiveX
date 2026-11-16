using ArchiveX.Application.Integrity;
using ArchiveX.Application.Storage;
using ArchiveX.Storage.Hashing;
using ArchiveX.Storage.Import;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Storage;

public static class DependencyInjection
{
    public static IServiceCollection AddArchiveXStorage(this IServiceCollection services)
    {
        services.AddSingleton<IContentHasher, Sha256ContentHasher>();
        services.AddSingleton<ManagedImporter>();
        services.AddSingleton<IManagedImporter>(sp => sp.GetRequiredService<ManagedImporter>());
        services.AddSingleton<IImportRecovery, ImportRecovery>();
        return services;
    }
}
