namespace ArchiveX.Application.Preview;

/// <summary>
/// A decoded image: 32-bit BGRA, premultiplied alpha, rows packed (stride = width × 4). Always bounded by
/// <see cref="PreviewLimits"/>; full-resolution pixels of large images are never kept.
/// </summary>
public sealed class RasterImage
{
    public RasterImage(int width, int height, ReadOnlyMemory<byte> pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (pixels.Length != (long)width * height * 4)
        {
            throw new ArgumentException("Pixel buffer size does not match the dimensions.", nameof(pixels));
        }

        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Width { get; }

    public int Height { get; }

    public ReadOnlyMemory<byte> Pixels { get; }

    /// <summary>True when at least one pixel is not fully opaque.</summary>
    public bool HasTransparency()
    {
        var span = Pixels.Span;
        for (var i = 3; i < span.Length; i += 4)
        {
            if (span[i] != 255)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Resource limits for decoding untrusted files. Values are fixed per build and documented in ARCHITECTURE.md.</summary>
public sealed record PreviewLimits
{
    public static PreviewLimits Default { get; } = new();

    /// <summary>Images larger than this are not decoded (thumbnail and preview show the fallback).</summary>
    public long MaxImageFileBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Declared pixel count above which an image is refused before decoding (decompression bombs).</summary>
    public long MaxImageSourcePixels { get; init; } = 300_000_000;

    /// <summary>Longest edge of a decoded preview image (downsampled on decode).</summary>
    public int PreviewMaxEdge { get; init; } = 4096;

    /// <summary>Pixel budget of one decoded preview image or rendered PDF page (64 MiB of BGRA).</summary>
    public long PreviewMaxPixels { get; init; } = 4096L * 4096;

    /// <summary>Animated images are shown animated only up to this file size; larger ones show their first frame.</summary>
    public long MaxAnimationBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>
    /// Animations with more frames are shown as a still picture (audit AUD-017: the renderer decodes every frame; together with
    /// the per-frame and canvas checks against <see cref="PreviewMaxPixels"/> this bounds what it is handed).
    /// </summary>
    public int MaxAnimationFrames { get; init; } = 2000;

    public int SmallThumbnailEdge { get; init; } = 96;

    public int LargeThumbnailEdge { get; init; } = 512;

    /// <summary>Text is read in chunks of this size.</summary>
    public int TextChunkBytes { get; init; } = 1024 * 1024;

    /// <summary>At most this much text is loaded into memory; the rest is reported as not shown.</summary>
    public long TextMaxBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Lines longer than this are shown as several display lines.</summary>
    public int TextMaxLineLength { get; init; } = 8000;

    /// <summary>Longest a single decode, render or metadata read may take.</summary>
    public TimeSpan OperationTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ThumbnailTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Concurrent thumbnail generations.</summary>
    public int ThumbnailWorkers { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
}

/// <summary>Why a preview could not be produced.</summary>
public enum PreviewFailure
{
    /// <summary>The bytes could not be read (permissions, locks, I/O errors, file gone).</summary>
    Unreadable = 1,

    /// <summary>The decoder rejected the content (corrupt or truncated file, unsupported variant or codec).</summary>
    Corrupt = 2,

    /// <summary>The file exceeds a resource limit.</summary>
    TooLarge = 3,

    /// <summary>The document is encrypted and needs a password.</summary>
    PasswordRequired = 4,

    /// <summary>The supplied password was wrong.</summary>
    PasswordIncorrect = 5,

    /// <summary>The file changed while it was being read; nothing was cached.</summary>
    ChangedDuringRead = 6,

    /// <summary>The decoder did not finish in time.</summary>
    TimedOut = 7,

    /// <summary>No installed component can decode this format.</summary>
    NotSupported = 8,
}

/// <summary>A preview operation failed in an expected way. Never thrown for cancellation.</summary>
public class PreviewException : Exception
{
    public PreviewException()
    {
    }

    public PreviewException(string message)
        : base(message)
    {
    }

    public PreviewException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PreviewException(PreviewFailure reason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }

    public PreviewFailure Reason { get; } = PreviewFailure.Corrupt;
}
