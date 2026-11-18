using ArchiveX.Application.Preview;
using ArchiveX.Preview.Pdf;

namespace ArchiveX.Preview.Isolation;

/// <summary>
/// PDF through the decoder worker (Phase 13.1): page count, page sizes, page renders and thumbnails are produced by
/// <see cref="Windows.Data.Pdf"/> in the worker; ArchiveX receives sizes and checked pixel buffers. The session holds no file
/// handle and no parsed document: every page render is a separate worker request that opens the file again (by ArchiveX's
/// handle) with the user's password, which stays in ArchiveX's memory for the session and is never logged or stored.
/// </summary>
public sealed class IsolatedPdfProvider : IPreviewProvider, IThumbnailProvider
{
    /// <summary>Same cap as the in-process renderer.</summary>
    private const int MaxRenderEdge = 8192;

    private readonly PdfPreviewProvider _shape;
    private readonly MediaWorkerPool _pool;
    private readonly PreviewLimits _limits;

    public IsolatedPdfProvider(MediaWorkerPool pool, PreviewLimits limits)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _shape = new PdfPreviewProvider(limits);
    }

    public string Name => "PDF (Windows.Data.Pdf, decoder worker)";

    public PreviewKind Kind => PreviewKind.Pdf;

    public IReadOnlySet<ContentFormat> SupportedFormats => _shape.SupportedFormats;

    public PreviewCapabilities Capabilities => _shape.Capabilities;

    public bool CanHandle(FileTypeInfo type) => _shape.CanHandle(type);

    public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) => _shape.CanCreateThumbnail(source, type);

    public async Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        var result = await OpenDocumentAsync(source, type, null, false, cancellationToken).ConfigureAwait(false);
        return new MediaFacts { PageCount = result.PageCount };
    }

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var result = await OpenDocumentAsync(source, type, options.Password, options.AllowOnlineOnlyDownload, cancellationToken).ConfigureAwait(false);
        return new Session(this, source, type, options.Password, result);
    }

    public async Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken)
    {
        var response = await _pool.ExecuteAsync(WorkerOperation.PdfThumbnail, source, type, _limits, maxEdge, (long)maxEdge * maxEdge,
            _limits.ThumbnailTimeout, false, cancellationToken).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return WorkerResults.SingleImage(response);
    }

    private async Task<PdfOpenResult> OpenDocumentAsync(PreviewSource source, FileTypeInfo type, string? password, bool allowRecall,
        CancellationToken cancellationToken)
    {
        var response = await _pool.ExecuteAsync(WorkerOperation.PdfOpen, source, type, _limits, 1, 1, _limits.OperationTimeout, allowRecall,
            cancellationToken, password: password).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        var result = WorkerJson.Read<PdfOpenResult>(response.Json);
        var sizes = Math.Min(result.PageCount, WorkerProtocol.MaxPdfPageSizes);
        if (result.PageCount < 0 || result.PageCount > 1_000_000 || result.Widths is null || result.Heights is null
            || result.Widths.Length != sizes || result.Heights.Length != sizes
            || result.Widths.Concat(result.Heights).Any(v => !double.IsFinite(v) || v < 0 || v > 1_000_000))
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned impossible page information.");
        }

        return result;
    }

    private sealed class Session(IsolatedPdfProvider owner, PreviewSource source, FileTypeInfo type, string? password, PdfOpenResult document)
        : IPdfPreviewSession
    {
        private bool _disposed;

        public PreviewKind Kind => PreviewKind.Pdf;

        public PreviewSource Source { get; } = source;

        public FileTypeInfo Type { get; } = type;

        public MediaFacts Facts { get; } = new() { PageCount = document.PageCount };

        public int PageCount { get; } = document.PageCount;

        public (double Width, double Height) GetPageSize(int pageIndex)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
            var i = Math.Min(pageIndex, document.Widths.Length - 1);
            return (document.Widths[i], document.Heights[i]);
        }

        public async Task<RasterImage> RenderPageAsync(int pageIndex, double scale, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
            if (!(scale > 0) || double.IsInfinity(scale))
            {
                throw new ArgumentOutOfRangeException(nameof(scale));
            }

            var limits = owner._limits;
            var response = await owner._pool.ExecuteAsync(WorkerOperation.PdfRender, Source, Type, limits, MaxRenderEdge, limits.PreviewMaxPixels,
                limits.OperationTimeout, false, cancellationToken, password: password, pageIndex: pageIndex, scale: Math.Min(scale, 64))
                .ConfigureAwait(false);
            SafeFile.EnsureUnchanged(Source);
            return WorkerResults.SingleImage(response);
        }

        public ValueTask DisposeAsync()
        {
            _disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
