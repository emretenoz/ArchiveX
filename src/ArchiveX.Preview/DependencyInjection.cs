using ArchiveX.Application.Jobs;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Recovery;
using ArchiveX.Preview.Detection;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Pdf;
using ArchiveX.Preview.Sources;
using ArchiveX.Preview.Text;
using ArchiveX.Preview.Thumbnails;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview;

/// <summary>Where untrusted image and media bytes are decoded.</summary>
public enum MediaDecoding
{
    /// <summary>In the restricted decoder worker process (the default and the only mode the app uses; Phase 13.1).</summary>
    Worker,

    /// <summary>In this process. Only for tests and benchmarks that measure the decoders themselves.</summary>
    InProcess,
}

public static class DependencyInjection
{
    /// <summary>Registers the preview engine. Provider order is selection order (first match wins).</summary>
    public static IServiceCollection AddArchiveXPreview(this IServiceCollection services, MediaDecoding decoding = MediaDecoding.Worker,
        MediaWorkerOptions? workerOptions = null)
    {
        services.AddSingleton(PreviewLimits.Default);
        services.AddSingleton<IFileTypeDetector, FileTypeDetector>();
        services.AddSingleton<IPreviewSourceResolver, PreviewSourceResolver>();

        if (decoding == MediaDecoding.Worker)
        {
            services.AddSingleton(sp => new MediaWorkerPool(workerOptions ?? new MediaWorkerOptions(), sp.GetService<ILogger<MediaWorkerPool>>()));
            services.AddSingleton<IPreviewProvider, IsolatedImageProvider>();
            services.AddSingleton<IPreviewProvider, IsolatedPdfProvider>();
            services.AddSingleton<IPreviewProvider, IsolatedMediaProvider>();
            services.AddSingleton<Application.Media.IMediaAnalyzer, IsolatedMediaAnalyzer>();
        }
        else
        {
            services.AddSingleton<IPreviewProvider, ImagePreviewProvider>();
            services.AddSingleton<IPreviewProvider, PdfPreviewProvider>();
            services.AddSingleton<IPreviewProvider, MediaPreviewProvider>();
            services.AddSingleton<Application.Media.IMediaAnalyzer, MediaAnalyzer>();
        }

        services.AddSingleton<IPreviewProvider, TextPreviewProvider>();

        services.AddSingleton<ThumbnailCache>();
        services.AddSingleton<IThumbnailCache>(sp => sp.GetRequiredService<ThumbnailCache>());
        services.AddSingleton<IThumbnailService, ThumbnailService>();
        services.AddSingleton<TemporaryCopies>();
        services.AddSingleton<IJobHandler, CacheMaintenanceJobHandler>();
        services.AddSingleton<IJobHandler, Content.ContentIndexJobHandler>();
        services.AddSingleton<IJobHandler, MediaAnalysisJobHandler>();
        services.AddSingleton<ITemporaryArtifactSource, OpenCopiesArtifactSource>();
        services.AddSingleton<PreviewService>();
        services.AddSingleton<IPreviewService>(sp => sp.GetRequiredService<PreviewService>());
        return services;
    }
}
