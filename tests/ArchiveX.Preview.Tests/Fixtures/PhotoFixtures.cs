using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>
/// Deterministic "photo-like" synthetic pictures (gradient background, overlapping shapes, mild noise) and the transformations
/// the Phase 13 similarity acceptance criterion names: resize, recompression and crop — all through the real WIC codecs.
/// </summary>
internal static class PhotoFixtures
{
    public static byte[] Pixels(int seed, int width, int height)
    {
        var rng = new Random(seed);
        var pixels = new byte[width * height * 4];
        var (r0, g0, b0) = (rng.Next(256), rng.Next(256), rng.Next(256));
        var (r1, g1, b1) = (rng.Next(256), rng.Next(256), rng.Next(256));
        var angle = rng.NextDouble() * Math.PI;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var t = ((x * Math.Cos(angle) + y * Math.Sin(angle)) / (width + height) + 0.5) % 1.0;
                var i = (y * width + x) * 4;
                pixels[i] = (byte)(b0 + (b1 - b0) * t);
                pixels[i + 1] = (byte)(g0 + (g1 - g0) * t);
                pixels[i + 2] = (byte)(r0 + (r1 - r0) * t);
                pixels[i + 3] = 255;
            }
        }

        var shapes = 6 + rng.Next(8);
        for (var s = 0; s < shapes; s++)
        {
            var cx = rng.Next(width);
            var cy = rng.Next(height);
            var rx = width / 12 + rng.Next(width / 4);
            var ry = height / 12 + rng.Next(height / 4);
            var ellipse = rng.Next(2) == 0;
            var (r, g, b) = ((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256));
            for (var y = Math.Max(0, cy - ry); y < Math.Min(height, cy + ry); y++)
            {
                for (var x = Math.Max(0, cx - rx); x < Math.Min(width, cx + rx); x++)
                {
                    var dx = (x - cx) / (double)rx;
                    var dy = (y - cy) / (double)ry;
                    if (ellipse && dx * dx + dy * dy > 1)
                    {
                        continue;
                    }

                    var i = (y * width + x) * 4;
                    pixels[i] = b;
                    pixels[i + 1] = g;
                    pixels[i + 2] = r;
                }
            }
        }

        for (var i = 0; i < pixels.Length; i += 4)
        {
            var n = rng.Next(-6, 7);
            pixels[i] = (byte)Math.Clamp(pixels[i] + n, 0, 255);
            pixels[i + 1] = (byte)Math.Clamp(pixels[i + 1] + n, 0, 255);
            pixels[i + 2] = (byte)Math.Clamp(pixels[i + 2] + n, 0, 255);
        }

        return pixels;
    }

    public static Task<byte[]> JpegAsync(int seed, int width = 640, int height = 480, float quality = 0.9f) =>
        EncodeJpegAsync(Pixels(seed, width, height), width, height, quality);

    public static async Task<byte[]> EncodeJpegAsync(byte[] bgra, int width, int height, float quality)
    {
        using var memory = new InMemoryRandomAccessStream();
        var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(quality, Windows.Foundation.PropertyType.Single) };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory, options);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
        await encoder.FlushAsync();
        return await ReadAsync(memory);
    }

    /// <summary>Decodes <paramref name="encoded"/>, optionally crops (fractions of each edge) and scales, then re-encodes as JPEG.</summary>
    public static async Task<byte[]> TransformAsync(byte[] encoded, double scale = 1, double cropFraction = 0, float quality = 0.9f)
    {
        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(encoded);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        input.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(input);
        var width = decoder.PixelWidth;
        var height = decoder.PixelHeight;
        var scaledWidth = (uint)Math.Max(8, Math.Round(width * scale));
        var scaledHeight = (uint)Math.Max(8, Math.Round(height * scale));
        var cropX = (uint)Math.Round(scaledWidth * cropFraction / 2);
        var cropY = (uint)Math.Round(scaledHeight * cropFraction / 2);
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledWidth,
            ScaledHeight = scaledHeight,
            InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds { X = cropX, Y = cropY, Width = scaledWidth - 2 * cropX, Height = scaledHeight - 2 * cropY },
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var pixels = data.DetachPixelData();
        return await EncodeJpegAsync(pixels, (int)(scaledWidth - 2 * cropX), (int)(scaledHeight - 2 * cropY), quality);
    }

    private static async Task<byte[]> ReadAsync(InMemoryRandomAccessStream stream)
    {
        var bytes = new byte[stream.Size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
