using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Imaging;

/// <summary>Decoding and encoding through the Windows Imaging Component (WIC) codecs installed with Windows.</summary>
internal static class WicImaging
{
    /// <summary>Opens a decoder over a read-only stream. Only the header is parsed here.</summary>
    public static async Task<BitmapDecoder> CreateDecoderAsync(IRandomAccessStream stream, CancellationToken cancellationToken) =>
        await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);

    /// <summary>Refuses images whose declared size exceeds the limits, before any pixel is decoded.</summary>
    public static void EnsureWithinLimits(BitmapDecoder decoder, PreviewLimits limits)
    {
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The image declares no pixels.");
        }

        if ((long)decoder.PixelWidth * decoder.PixelHeight > limits.MaxImageSourcePixels)
        {
            throw new PreviewException(PreviewFailure.TooLarge,
                $"The image declares {decoder.PixelWidth}×{decoder.PixelHeight} pixels, more than the preview limit.");
        }
    }

    /// <summary>
    /// Decodes frame 0, downsampled (high-quality Fant filter) so the longest edge is at most <paramref name="maxEdge"/>
    /// and the pixel count at most <paramref name="maxPixels"/>. EXIF orientation is applied; colors are converted to sRGB.
    /// Only the downsampled pixels are ever materialized in managed memory.
    /// </summary>
    public static async Task<RasterImage> DecodeAsync(BitmapDecoder decoder, int maxEdge, long maxPixels, CancellationToken cancellationToken)
    {
        double width = decoder.OrientedPixelWidth, height = decoder.OrientedPixelHeight;
        var scale = Math.Min(1.0, Math.Min(maxEdge / Math.Max(width, height), Math.Sqrt(maxPixels / (width * height))));
        var transform = new BitmapTransform
        {
            // Scaling is expressed in the stored (unrotated) orientation; the factor is the same on both axes.
            ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };

        using var bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb)
            .AsTask(cancellationToken).ConfigureAwait(false);
        return ToRaster(bitmap);
    }

    public static RasterImage ToRaster(SoftwareBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using var converted = bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 && bitmap.BitmapAlphaMode == BitmapAlphaMode.Premultiplied
            ? null
            : SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var source = converted ?? bitmap;
        var pixels = new byte[source.PixelWidth * source.PixelHeight * 4];
        source.CopyToBuffer(pixels.AsBuffer());
        return new RasterImage(source.PixelWidth, source.PixelHeight, pixels);
    }

    /// <summary>
    /// Frame 0 as <paramref name="size"/>×<paramref name="size"/> luma values (row-major) for fingerprints: decoded downsampled by
    /// WIC (never at full resolution), EXIF orientation applied, sRGB, transparent areas composited over white. Call
    /// <see cref="EnsureWithinLimits"/> first.
    /// </summary>
    public static async Task<byte[]> DecodeLumaAsync(BitmapDecoder decoder, int size, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var transform = new BitmapTransform { ScaledWidth = (uint)size, ScaledHeight = (uint)size, InterpolationMode = BitmapInterpolationMode.Fant };
        var provider = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(cancellationToken).ConfigureAwait(false);
        var bgra = provider.DetachPixelData();
        if (bgra.Length < size * size * 4)
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned fewer pixels than requested.");
        }

        var luma = new byte[size * size];
        for (var i = 0; i < luma.Length; i++)
        {
            var o = i * 4;
            var white = 255 - bgra[o + 3]; // premultiplied: adding (1 - alpha) × white composites over white
            var b = bgra[o] + white;
            var g = bgra[o + 1] + white;
            var r = bgra[o + 2] + white;
            luma[i] = (byte)Math.Clamp((int)Math.Round(0.299 * r + 0.587 * g + 0.114 * b), 0, 255);
        }

        return luma;
    }

    /// <summary>
    /// What an animated image asks of a renderer that decodes every frame itself (XAML): the frame count (counting stops after
    /// <paramref name="maxFrames"/> + 1), the largest frame's declared pixel count, and the canvas (GIF logical screen) when stated.
    /// Only headers are read; no frame is decoded (audit AUD-017).
    /// </summary>
    public static async Task<(int Frames, long LargestFramePixels, long CanvasPixels)> InspectFramesAsync(BitmapDecoder decoder, int maxFrames, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        var frames = (int)Math.Min(decoder.FrameCount, (uint)maxFrames + 1);
        long largest = (long)decoder.PixelWidth * decoder.PixelHeight;
        for (var i = 1; i < frames; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var frame = await decoder.GetFrameAsync((uint)i).AsTask(cancellationToken).ConfigureAwait(false);
                largest = Math.Max(largest, (long)frame.PixelWidth * frame.PixelHeight);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A frame the decoder cannot even describe (seen: arithmetic overflow for a 60000×60000 frame) is never animated.
                return (int.MaxValue, long.MaxValue, 0);
            }
        }

        long canvas = 0;
        try
        {
            var values = await decoder.BitmapContainerProperties.GetPropertiesAsync(["/logscrdesc/Width", "/logscrdesc/Height"]).AsTask(cancellationToken).ConfigureAwait(false);
            if (values.TryGetValue("/logscrdesc/Width", out var w) && values.TryGetValue("/logscrdesc/Height", out var h)
                && w.Value is ushort width && h.Value is ushort height)
            {
                canvas = (long)width * height;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // not a GIF, or no logical screen descriptor: the frames decide
        }

        return ((int)decoder.FrameCount, largest, canvas);
    }

    /// <summary>EXIF orientation (1–8) when the image declares one; null otherwise or when the format has no metadata.</summary>
    public static async Task<int?> ReadOrientationAsync(BitmapDecoder decoder, CancellationToken cancellationToken)
    {
        try
        {
            var values = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.Orientation"]).AsTask(cancellationToken).ConfigureAwait(false);
            return values.TryGetValue("System.Photo.Orientation", out var value) && value.Value is ushort orientation and >= 1 and <= 8
                ? orientation
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // formats without a metadata reader throw; orientation is simply unknown
        }
    }

    /// <summary>Encodes as PNG (lossless, keeps transparency) or JPEG (quality 0.85).</summary>
    public static async Task<byte[]> EncodeAsync(RasterImage image, bool png, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        using var memory = new InMemoryRandomAccessStream();
        BitmapEncoder encoder;
        if (png)
        {
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memory).AsTask(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.85f, PropertyType.Single) };
            encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory, options).AsTask(cancellationToken).ConfigureAwait(false);
        }

        encoder.SetPixelData(BitmapPixelFormat.Bgra8, png ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore,
            (uint)image.Width, (uint)image.Height, 96, 96, image.Pixels.ToArray());
        await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);
        return await ReadAllAsync(memory, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadAllAsync(IRandomAccessStream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length).AsTask(cancellationToken).ConfigureAwait(false);
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>Decodes an encoded image held in memory (for example a rendered PDF page or a shell thumbnail).</summary>
    public static async Task<RasterImage> DecodeEncodedAsync(IRandomAccessStream encoded, int maxEdge, long maxPixels, CancellationToken cancellationToken)
    {
        var decoder = await CreateDecoderAsync(encoded, cancellationToken).ConfigureAwait(false);
        return await DecodeAsync(decoder, maxEdge, maxPixels, cancellationToken).ConfigureAwait(false);
    }
}
