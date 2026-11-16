using System.Runtime.InteropServices;
using ArchiveX.Application.Preview;
using ArchiveX.Preview.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Pdf;

/// <summary>
/// Read-only PDF rendering with <see cref="Windows.Data.Pdf"/> (the renderer built into Windows). It draws pages only:
/// no JavaScript, forms, links, attachments or other active content are processed, and nothing is sent anywhere.
/// Encrypted documents need the user's password, which is used for this session only (never stored or logged).
/// </summary>
public sealed class PdfPreviewProvider : IPreviewProvider, IThumbnailProvider
{
    private const int MaxRenderEdge = 8192;
    private static readonly HashSet<ContentFormat> Formats = [ContentFormat.Pdf];

    private readonly PreviewLimits _limits;

    public PdfPreviewProvider(PreviewLimits limits) => _limits = limits ?? throw new ArgumentNullException(nameof(limits));

    public string Name => "PDF (Windows.Data.Pdf)";

    public PreviewKind Kind => PreviewKind.Pdf;

    public IReadOnlySet<ContentFormat> SupportedFormats => Formats;

    public PreviewCapabilities Capabilities => PreviewCapabilities.Thumbnail | PreviewCapabilities.FullPreview | PreviewCapabilities.Facts;

    public bool CanHandle(FileTypeInfo type) => type is not null && Formats.Contains(type.Format);

    public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) => CanHandle(type);

    public async Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        await using var session = await OpenDocumentAsync(source, type, null, cancellationToken).ConfigureAwait(false);
        return session.Facts;
    }

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        return await OpenDocumentAsync(source, type, options.Password, cancellationToken).ConfigureAwait(false);
    }

    public async Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken)
    {
        await using var session = await OpenDocumentAsync(source, type, null, cancellationToken).ConfigureAwait(false);
        if (session.PageCount == 0)
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The document has no pages.");
        }

        var (width, height) = session.GetPageSize(0);
        var scale = maxEdge / Math.Max(width, height);
        return await session.RenderPageAsync(0, scale, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PdfSession> OpenDocumentAsync(PreviewSource source, FileTypeInfo type, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        FileStream? file = null;
        IRandomAccessStream? stream = null;
        try
        {
            return await Guard.RunAsync(
                async ct =>
                {
                    file = SafeFile.OpenRead(source.Path, sequential: false);
                    stream = file.AsRandomAccessStream();
                    PdfDocument document;
                    try
                    {
                        document = string.IsNullOrEmpty(password)
                            ? await PdfDocument.LoadFromStreamAsync(stream).AsTask(ct).ConfigureAwait(false)
                            : await PdfDocument.LoadFromStreamAsync(stream, password).AsTask(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex.HResult == Guard.ErrorWrongPassword)
                    {
                        throw string.IsNullOrEmpty(password)
                            ? new PreviewException(PreviewFailure.PasswordRequired, "The document is password protected.")
                            : new PreviewException(PreviewFailure.PasswordIncorrect, "The password is not correct.");
                    }

                    var session = new PdfSession(source, type, document, file, stream, _limits);
                    file = null; // owned by the session from here on
                    stream = null;
                    return session;
                },
                _limits.OperationTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            stream?.Dispose();
            if (file is not null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Holds one shared read-only handle while open (the renderer reads pages on demand). Renders are serialized.
    /// </summary>
    private sealed class PdfSession : IPdfPreviewSession
    {
        private readonly PdfDocument _document;
        private readonly FileStream _file;
        private readonly IRandomAccessStream _stream;
        private readonly PreviewLimits _limits;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _disposed;

        public PdfSession(PreviewSource source, FileTypeInfo type, PdfDocument document, FileStream file, IRandomAccessStream stream, PreviewLimits limits)
        {
            Source = source;
            Type = type;
            _document = document;
            _file = file;
            _stream = stream;
            _limits = limits;
            PageCount = (int)document.PageCount;
            Facts = new MediaFacts { PageCount = PageCount };
        }

        public PreviewKind Kind => PreviewKind.Pdf;

        public PreviewSource Source { get; }

        public FileTypeInfo Type { get; }

        public MediaFacts Facts { get; }

        public int PageCount { get; }

        public (double Width, double Height) GetPageSize(int pageIndex)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
            try
            {
                using var page = _document.GetPage((uint)pageIndex);
                return (page.Size.Width, page.Size.Height);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
            {
                throw Guard.Map(ex);
            }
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

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await Guard.RunAsync(
                    async ct =>
                    {
                        using var page = _document.GetPage((uint)pageIndex);
                        var (width, height) = Fit(page.Size.Width * scale, page.Size.Height * scale);
                        using var output = new InMemoryRandomAccessStream();
                        var options = new PdfPageRenderOptions
                        {
                            DestinationWidth = width,
                            DestinationHeight = height,
                            BackgroundColor = new Windows.UI.Color { A = 255, R = 255, G = 255, B = 255 },
                        };
                        await page.RenderToStreamAsync(output, options).AsTask(ct).ConfigureAwait(false);
                        output.Seek(0);
                        return await WicImaging.DecodeEncodedAsync(output, MaxRenderEdge, _limits.PreviewMaxPixels, ct).ConfigureAwait(false);
                    },
                    _limits.OperationTimeout,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Keeps a render inside the pixel budget and the maximum edge, preserving the aspect ratio.</summary>
        private (uint Width, uint Height) Fit(double width, double height)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            var factor = Math.Min(1.0, Math.Min(MaxRenderEdge / Math.Max(width, height), Math.Sqrt(_limits.PreviewMaxPixels / (width * height))));
            return ((uint)Math.Max(1, Math.Floor(width * factor)), (uint)Math.Max(1, Math.Floor(height * factor)));
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _disposed = true;
                _stream.Dispose();
                await _file.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }
        }
    }
}
