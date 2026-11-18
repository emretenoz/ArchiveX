using ArchiveX.Application.Jobs;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Recovery;
using ArchiveX.Preview.Detection;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Pdf;
using ArchiveX.Preview.Sources;
using ArchiveX.Preview.Text;
using ArchiveX.Preview.Thumbnails;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Preview;

public static class DependencyInjection
{
    /// <summary>Registers the preview engine. Provider order is selection order (first match wins).</summary>
    public static IServiceCollection AddArchiveXPreview(this IServiceCollection services)
    {
        services.AddSingleton(PreviewLimits.Default);
        services.AddSingleton<IFileTypeDetector, FileTypeDetector>();
        services.AddSingleton<IPreviewSourceResolver, PreviewSourceResolver>();

        services.AddSingleton<IPreviewProvider, ImagePreviewProvider>();
        services.AddSingleton<IPreviewProvider, PdfPreviewProvider>();
        services.AddSingleton<IPreviewProvider, MediaPreviewProvider>();
        services.AddSingleton<IPreviewProvider, TextPreviewProvider>();

        services.AddSingleton<ThumbnailCache>();
        services.AddSingleton<IThumbnailCache>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<IThumbnailService, ThumbnailService>();
        services.AddSingleton<TemporaryCopies>();
        services.AddSingleton<IJobHandler, CacheMaintenanceJobHandler>();
        services.AddSingleton<IJobHandler, Content.ContentIndexJobHandler>();
        services.AddSingleton<Application.Media.IMediaAnalyzer, MediaAnalyzer>();
        services.AddSingleton<IJobHandler, MediaAnalysisJobHandler>();
        services.AddSingleton<ITemporaryArtifactSource, OpenCopiesArtifactSource>();
        services.AddSingleton<PreviewService>();
        services.AddSingleton<IPreviewService>(sp => sp.GetRequiredService<PreviewService>());
        return services;
    }
}
