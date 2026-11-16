using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.App.Services;

/// <summary>Turns preview engine output into XAML image sources. Must be called on the UI thread.</summary>
public static class PreviewImages
{
    /// <summary>Decodes an encoded thumbnail at the size it is shown (keeps list memory small).</summary>
    public static async Task<ImageSource> FromEncodedAsync(ReadOnlyMemory<byte> encoded, int decodePixelWidth)
    {
        var bitmap = new BitmapImage { DecodePixelWidth = decodePixelWidth, DecodePixelType = DecodePixelType.Physical };
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(encoded.ToArray().AsBuffer());
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    /// <summary>Copies decoded BGRA pixels into a bitmap (no second decode).</summary>
    public static ImageSource FromRaster(RasterImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var bitmap = new WriteableBitmap(image.Width, image.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(image.Pixels.Span);
        }

        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>Animated images (GIF) are handed to the XAML decoder, which plays them.</summary>
    public static async Task<ImageSource> AnimatedAsync(ReadOnlyMemory<byte> bytes)
    {
        var bitmap = new BitmapImage { AutoPlay = true };
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.ToArray().AsBuffer());
        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}
