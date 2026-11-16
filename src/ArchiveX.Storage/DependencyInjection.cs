using ArchiveX.Application.Integrity;
using ArchiveX.Storage.Hashing;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Storage;

public static class DependencyInjection
{
    public static IServiceCollection AddArchiveXStorage(this IServiceCollection services)
    {
        services.AddSingleton<IContentHasher, Sha256ContentHasher>();
        return services;
    }
}
