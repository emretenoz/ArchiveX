using ArchiveX.Application.Preview;
using Windows.Graphics.Imaging;

namespace ArchiveX.Preview.Imaging;

/// <summary>
/// JPEG, PNG, GIF, BMP, WebP, TIFF, ICO and HEIF through WIC. WebP and HEIF need the codecs Windows installs
/// (Web Media Extensions / HEIF Image Extensions); without them the result is <see cref="PreviewFailure.NotSupported"/>.
/// Large images are downsampled while decoding; the file handle is released before <see cref="OpenAsync"/> returns.
/// </summary>
public sealed class ImagePreviewProvider : IPreviewProvider, IThumbnailProvider
{
    private static readonly HashSet<ContentFormat> Formats =
    [
        ContentFormat.Jpeg, ContentFormat.Png, ContentFormat.Gif, ContentFormat.Bmp, ContentFormat.Webp,
        ContentFormat.Tiff, ContentFormat.Ico, ContentFormat.Heif,
    ];

    private readonly PreviewLimits _limits;

    public ImagePreviewProvider(PreviewLimits limits) => _limits = limits ?? throw new ArgumentNullException(nameof(limits));

    public string Name => "Image (WIC)";

    public PreviewKind Kind => PreviewKind.Image;

    public IReadOnlySet<ContentFormat> SupportedFormats => Formats;

    public PreviewCapabilities Capabilities => PreviewCapabilities.Thumbnail | PreviewCapabilities.FullPreview | PreviewCapabilities.Facts;

    public bool CanHandle(FileTypeInfo type) => type is not null && Formats.Contains(type.Format);

    public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) => CanHandle(type);

    public Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken) =>
        WithDecoderAsync(source, async (decoder, ct) => new MediaFacts
        {
            Width = (int)decoder.OrientedPixelWidth,
            Height = (int)decoder.OrientedPixelHeight,
            Orientation = await WicImaging.ReadOrientationAsync(decoder, ct).ConfigureAwait(false),
            FrameCount = decoder.FrameCount > 1 ? (int)decoder.FrameCount : null,
        }, cancellationToken);

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        var session = await WithDecoderAsync(source, async (decoder, ct) =>
        {
            WicImaging.EnsureWithinLimits(decoder, _limits);
            var orientation = await WicImaging.ReadOrientationAsync(decoder, ct).ConfigureAwait(false);
            var image = await WicImaging.DecodeAsync(decoder, _limits.PreviewMaxEdge, _limits.PreviewMaxPixels, ct).ConfigureAwait(false);
            var width = (int)decoder.OrientedPixelWidth;
            var height = (int)decoder.OrientedPixelHeight;
            var frames = (int)decoder.FrameCount;
            var facts = new MediaFacts { Width = width, Height = height, Orientation = orientation, FrameCount = frames > 1 ? frames : null };
            return new ImageSession(source, type, facts, image, width, height,
                canAnimate: frames > 1 && source.Length <= _limits.MaxAnimationBytes && await CanAnimateAsync(decoder, ct).ConfigureAwait(false));
        }, cancellationToken).ConfigureAwait(false);

        SafeFile.EnsureUnchanged(source); // never show (or cache) pixels from a file that changed mid-read
        return session;
    }

    public async Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken)
    {
        var image = await WithDecoderAsync(source, async (decoder, ct) =>
        {
            WicImaging.EnsureWithinLimits(decoder, _limits);
            return await WicImaging.DecodeAsync(decoder, maxEdge, (long)maxEdge * maxEdge, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return image;
    }

    /// <summary>
    /// Audit AUD-017: the original bytes of an animation go to the renderer (XAML), which decodes every frame itself, so the
    /// preview pixel limits are checked here for <i>every</i> frame and for the canvas, not only for frame 0. Above any limit the
    /// still (downsampled) first frame is shown instead.
    /// </summary>
    internal async Task<bool> CanAnimateAsync(BitmapDecoder decoder, CancellationToken ct)
    {
        var (frames, largest, canvas) = await WicImaging.InspectFramesAsync(decoder, _limits.MaxAnimationFrames, ct).ConfigureAwait(false);
        return frames <= _limits.MaxAnimationFrames && largest <= _limits.PreviewMaxPixels && canvas <= _limits.PreviewMaxPixels;
    }

    private Task<T> WithDecoderAsync<T>(PreviewSource source, Func<BitmapDecoder, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > _limits.MaxImageFileBytes)
        {
            throw new PreviewException(PreviewFailure.TooLarge, "The image file is larger than the preview limit.");
        }

        return Guard.RunAsync(
            async ct =>
            {
                await using var file = SafeFile.OpenRead(source.Path, sequential: false);
                using var stream = file.AsRandomAccessStream();
                var decoder = await WicImaging.CreateDecoderAsync(stream, ct).ConfigureAwait(false);
                return await work(decoder, ct).ConfigureAwait(false);
            },
            _limits.OperationTimeout,
            cancellationToken);
    }

    private sealed class ImageSession(
        PreviewSource source, FileTypeInfo type, MediaFacts facts, RasterImage image, int width, int height, bool canAnimate) : IImagePreviewSession
    {
        public PreviewKind Kind => PreviewKind.Image;

        public PreviewSource Source { get; } = source;

        public FileTypeInfo Type { get; } = type;

        public MediaFacts Facts { get; } = facts;

        public int PixelWidth { get; } = width;

        public int PixelHeight { get; } = height;

        public RasterImage Image { get; } = image;

        public bool IsDownsampled => Image.Width < PixelWidth || Image.Height < PixelHeight;

        public bool CanAnimate { get; } = canAnimate;

        public async Task<ReadOnlyMemory<byte>> ReadAnimationAsync(CancellationToken cancellationToken)
        {
            if (!CanAnimate)
            {
                throw new InvalidOperationException("This image cannot be animated.");
            }

            try
            {
                await using var file = SafeFile.OpenRead(Source.Path);
                var bytes = new byte[Source.Length];
                await file.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                SafeFile.EnsureUnchanged(Source);
                return bytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw SafeFile.Unreadable(ex);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask; // no handle is held after opening
    }
}
