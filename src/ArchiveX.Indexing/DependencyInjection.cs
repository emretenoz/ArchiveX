using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Indexing.Scanning;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Indexing;

public static class DependencyInjection
{
    public static IServiceCollection AddArchiveXIndexing(this IServiceCollection services)
    {
        services.AddSingleton<IFolderScanner, FolderScanner>();
        services.AddSingleton<IJobHandler, FolderScanJobHandler>();
        services.AddSingleton<IJobHandler, SourceRemovalJobHandler>();
        return services;
    }
}
