using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Imaging;

/// <summary>A composited animation frame (canvas-sized BGRA, premultiplied) and how long it is shown.</summary>
internal sealed record AnimationFrame(int Width, int Height, int DelayMs, byte[] Pixels);

/// <summary>
/// Phase 13.1: animated GIFs are no longer handed to XAML as the original (untrusted) bytes. The worker decodes and composites the
/// frames (GIF disposal rules) into canvas-sized pixel buffers within strict limits; ArchiveX checks them and encodes its own GIF
/// from those pixels (<see cref="EncodeAsync"/>), which is all XAML ever decodes.
/// </summary>
internal static class GifAnimation
{
    /// <summary>Decodes and composites every frame; throws <see cref="PreviewException"/> (TooLarge) above the limits.</summary>
    public static async Task<IReadOnlyList<AnimationFrame>> DecodeFramesAsync(BitmapDecoder decoder, PreviewLimits limits, long maxTotalPixels, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(decoder);
        ArgumentNullException.ThrowIfNull(limits);
        var (canvasWidth, canvasHeight) = await CanvasAsync(decoder, ct).ConfigureAwait(false);
        var frames = (int)decoder.FrameCount;
        if (frames > limits.MaxAnimationFrames || (long)canvasWidth * canvasHeight > limits.PreviewMaxPixels
            || (long)canvasWidth * canvasHeight * frames > maxTotalPixels || canvasWidth > limits.PreviewMaxEdge || canvasHeight > limits.PreviewMaxEdge)
        {
            throw new PreviewException(PreviewFailure.TooLarge, "The animation is larger than the animation limits.");
        }

        var canvas = new byte[canvasWidth * canvasHeight * 4];
        var result = new List<AnimationFrame>(frames);
        for (var i = 0; i < frames; i++)
        {
            ct.ThrowIfCancellationRequested();
            var frame = await decoder.GetFrameAsync((uint)i).AsTask(ct).ConfigureAwait(false);
            var values = await frame.BitmapProperties.GetPropertiesAsync(["/imgdesc/Left", "/imgdesc/Top", "/grctlext/Delay", "/grctlext/Disposal"])
                .AsTask(ct).ConfigureAwait(false);
            int Value(string key) => values.TryGetValue(key, out var v) && v.Value is ushort u ? u : v?.Value is byte b ? b : 0;
            var left = Value("/imgdesc/Left");
            var top = Value("/imgdesc/Top");
            var delay = Math.Clamp(Value("/grctlext/Delay") * 10, 20, 65_000); // centiseconds; browsers treat < 20 ms as 100 ms
            var disposal = Value("/grctlext/Disposal");
            var width = (int)frame.PixelWidth;
            var height = (int)frame.PixelHeight;
            if ((long)width * height > limits.PreviewMaxPixels)
            {
                throw new PreviewException(PreviewFailure.TooLarge, "A frame is larger than the preview limit.");
            }

            var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);
            var pixels = data.DetachPixelData();
            if (pixels.Length < width * height * 4)
            {
                throw new PreviewException(PreviewFailure.Corrupt, "A frame returned fewer pixels than declared.");
            }

            var previous = disposal == 3 ? (byte[])canvas.Clone() : null;
            Draw(canvas, canvasWidth, canvasHeight, pixels, width, height, left, top);
            result.Add(new AnimationFrame(canvasWidth, canvasHeight, delay, (byte[])canvas.Clone()));
            if (disposal == 2)
            {
                Clear(canvas, canvasWidth, canvasHeight, left, top, width, height);
            }
            else if (previous is not null)
            {
                canvas = previous;
            }
        }

        return result;
    }

    /// <summary>Encodes frames (already validated by the caller) as a looping GIF with ArchiveX's own encoder.</summary>
    public static async Task<byte[]> EncodeAsync(IReadOnlyList<AnimationFrame> frames, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frames);
        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.GifEncoderId, memory).AsTask(ct).ConfigureAwait(false);
        await encoder.BitmapContainerProperties.SetPropertiesAsync(
        [
            new KeyValuePair<string, BitmapTypedValue>("/appext/application", new BitmapTypedValue("NETSCAPE2.0"u8.ToArray(), Windows.Foundation.PropertyType.UInt8Array)),
            new KeyValuePair<string, BitmapTypedValue>("/appext/data", new BitmapTypedValue(new byte[] { 3, 1, 0, 0, 0 }, Windows.Foundation.PropertyType.UInt8Array)),
        ]).AsTask(ct).ConfigureAwait(false);
        for (var i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i > 0)
            {
                await encoder.GoToNextFrameAsync().AsTask(ct).ConfigureAwait(false);
            }

            var f = frames[i];
            await encoder.BitmapProperties.SetPropertiesAsync(
                [new KeyValuePair<string, BitmapTypedValue>("/grctlext/Delay", new BitmapTypedValue((ushort)Math.Clamp(f.DelayMs / 10, 2, 6500), Windows.Foundation.PropertyType.UInt16))])
                .AsTask(ct).ConfigureAwait(false);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)f.Width, (uint)f.Height, 96, 96, f.Pixels);
        }

        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);
        return await WicImaging.ReadAllAsync(memory, ct).ConfigureAwait(false);
    }

    private static async Task<(int Width, int Height)> CanvasAsync(BitmapDecoder decoder, CancellationToken ct)
    {
        try
        {
            var values = await decoder.BitmapContainerProperties.GetPropertiesAsync(["/logscrdesc/Width", "/logscrdesc/Height"]).AsTask(ct).ConfigureAwait(false);
            if (values.TryGetValue("/logscrdesc/Width", out var w) && values.TryGetValue("/logscrdesc/Height", out var h) && w.Value is ushort width
                && h.Value is ushort height && width > 0 && height > 0)
            {
                return (width, height);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // no logical screen descriptor: use the first frame
        }

        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight);
    }

    private static void Draw(byte[] canvas, int cw, int ch, byte[] frame, int fw, int fh, int left, int top)
    {
        for (var y = 0; y < fh; y++)
        {
            var cy = top + y;
            if (cy < 0 || cy >= ch)
            {
                continue;
            }

            for (var x = 0; x < fw; x++)
            {
                var cx = left + x;
                if (cx < 0 || cx >= cw)
                {
                    continue;
                }

                var s = (y * fw + x) * 4;
                if (frame[s + 3] == 0)
                {
                    continue; // transparent pixel: the canvas below shows through
                }

                var d = (cy * cw + cx) * 4;
                canvas[d] = frame[s];
                canvas[d + 1] = frame[s + 1];
                canvas[d + 2] = frame[s + 2];
                canvas[d + 3] = frame[s + 3];
            }
        }
    }

    private static void Clear(byte[] canvas, int cw, int ch, int left, int top, int fw, int fh)
    {
        for (var y = Math.Max(0, top); y < Math.Min(ch, top + fh); y++)
        {
            Array.Clear(canvas, (y * cw + Math.Max(0, left)) * 4, Math.Max(0, Math.Min(cw, left + fw) - Math.Max(0, left)) * 4);
        }
    }

    /// <summary>Reads the whole animation: used by the worker over its handle-backed source.</summary>
    public static async Task<IReadOnlyList<AnimationFrame>> ReadAsync(PreviewSource source, PreviewLimits limits, long maxTotalPixels, CancellationToken ct)
    {
        await using var file = SafeFile.OpenRead(source, sequential: false);
        using var stream = file.AsRandomAccessStream();
        var decoder = await WicImaging.CreateDecoderAsync(stream, ct).ConfigureAwait(false);
        var frames = await DecodeFramesAsync(decoder, limits, maxTotalPixels, ct).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return frames;
    }

}
