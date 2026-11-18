using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Isolation;

/// <summary>
/// Operations the decoder worker performs (Phase 13.1, docs/MEDIA_WORKER.md). A closed set: the worker dispatches by value and
/// answers anything else with <see cref="WorkerProtocol.ErrorResponse"/>. Values are part of the protocol version.
/// </summary>
public enum WorkerOperation : ushort
{
    /// <summary>Worker → ArchiveX, once at start-up: protocol version and the worker's own process id.</summary>
    Hello = 1,

    ImageFacts = 10,
    ImageOpen = 11,
    ImageThumbnail = 12,

    /// <summary>The composited frames of an animated GIF (raw pixels; ArchiveX encodes them itself).</summary>
    AnimationFrames = 13,

    MediaFacts = 20,
    MediaThumbnail = 21,
    MediaOpen = 22,

    Analyze = 30,

    /// <summary>Page count and page sizes of a PDF (with the user's password when given).</summary>
    PdfOpen = 40,

    /// <summary>One rendered PDF page as pixels.</summary>
    PdfRender = 41,

    PdfThumbnail = 42,
}

/// <summary>One decode request: the file (as a handle in the worker), its type and the limits that apply.</summary>
internal sealed record WorkerRequest
{
    /// <summary>Handle value valid in the worker process (duplicated into it by ArchiveX); 0 when none.</summary>
    public long Handle { get; init; }

    public string Path { get; init; } = string.Empty;

    public string Extension { get; init; } = string.Empty;

    public int StorageKind { get; init; }

    public long Length { get; init; }

    public long LastWriteMs { get; init; }

    public int Format { get; init; }

    public int Category { get; init; }

    public string MimeType { get; init; } = "application/octet-stream";

    public bool ExtensionMismatch { get; init; }

    public int MaxEdge { get; init; }

    public long MaxImageFileBytes { get; init; }

    public long MaxImageSourcePixels { get; init; }

    public int PreviewMaxEdge { get; init; }

    public long PreviewMaxPixels { get; init; }

    public long MaxAnimationBytes { get; init; }

    public int MaxAnimationFrames { get; init; }

    public int LargeThumbnailEdge { get; init; }

    public int OperationTimeoutMs { get; init; }

    public int ThumbnailTimeoutMs { get; init; }

    /// <summary>PDF only: the user's password for this request (kept in memory, never logged).</summary>
    public string Password { get; init; } = string.Empty;

    /// <summary>PDF render only.</summary>
    public int PageIndex { get; init; }

    /// <summary>PDF render only (1.0 = 96 DPI).</summary>
    public double Scale { get; init; }

    public PreviewLimits ToLimits() => new()
    {
        MaxImageFileBytes = MaxImageFileBytes,
        MaxImageSourcePixels = MaxImageSourcePixels,
        PreviewMaxEdge = PreviewMaxEdge,
        PreviewMaxPixels = PreviewMaxPixels,
        MaxAnimationBytes = MaxAnimationBytes,
        MaxAnimationFrames = MaxAnimationFrames,
        LargeThumbnailEdge = LargeThumbnailEdge,
        OperationTimeout = TimeSpan.FromMilliseconds(OperationTimeoutMs),
        ThumbnailTimeout = TimeSpan.FromMilliseconds(ThumbnailTimeoutMs),
    };
}

/// <summary>A pixel buffer in a response (BGRA, premultiplied), with a display delay for animation frames.</summary>
internal sealed record WorkerImage(int Width, int Height, int DelayMs, byte[] Pixels);

/// <summary>A response: a JSON document of a fixed DTO type and zero or more pixel buffers.</summary>
internal sealed record WorkerResponse(string Json, IReadOnlyList<WorkerImage> Images)
{
    public static WorkerResponse Of<T>(T value, params WorkerImage[] images) =>
        new(JsonSerializer.Serialize(value, WorkerJson.Options), images);
}

/// <summary>Result DTOs (fixed types only; never polymorphic).</summary>
internal sealed record ImageOpenResult(MediaFacts Facts, int PixelWidth, int PixelHeight, bool CanAnimate);

internal sealed record MediaOpenResult(MediaFacts Facts, bool Playable);

internal sealed record AnimationResult(int CanvasWidth, int CanvasHeight, int FrameCount);

internal sealed record EmptyResult;

/// <summary>PDF page count and the sizes of the first <see cref="WorkerProtocol.MaxPdfPageSizes"/> pages (DIPs, rotation applied).</summary>
internal sealed record PdfOpenResult(int PageCount, double[] Widths, double[] Heights);

internal static class WorkerJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        MaxDepth = 8,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static T Read<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options) ?? throw new WorkerProtocolException("The worker returned an empty result.");
        }
        catch (JsonException ex)
        {
            throw new WorkerProtocolException("The worker returned a malformed result: " + ex.Message);
        }
    }
}

/// <summary>The worker broke the protocol (malformed, oversized, unexpected or truncated message). The worker is discarded.</summary>
public sealed class WorkerProtocolException : IOException
{
    public WorkerProtocolException()
    {
    }

    public WorkerProtocolException(string message)
        : base(message)
    {
    }

    public WorkerProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Framing and bounded binary encoding. Frame: <c>magic u32 · version u16 · operation u16 · request id u32 · payload length u32</c>,
/// little-endian, then the payload. Every length is checked against a fixed maximum before anything is allocated; strings are UTF-8
/// with a length prefix and a per-field maximum.
/// </summary>
internal static class WorkerProtocol
{
    public const uint Magic = 0x574D_5841; // "AXMW"
    public const ushort Version = 1;
    public const int HeaderSize = 16;

    /// <summary>Requests are small (a handle, a path and limits).</summary>
    public const int MaxRequestBytes = 64 * 1024;

    /// <summary>
    /// Largest response: animation frames are bounded by <see cref="MaxAnimationPixels"/> (128 MiB of pixels), a preview by
    /// <see cref="PreviewLimits.PreviewMaxPixels"/>; plus the JSON part.
    /// </summary>
    public const int MaxResponseBytes = 140 * 1024 * 1024;

    public const int MaxJsonBytes = 1024 * 1024;
    public const int MaxImages = 2000;
    public const long MaxAnimationPixels = 32L * 1024 * 1024;
    public const int MaxPathChars = 32_767;

    /// <summary>Page sizes sent for a PDF; later pages are assumed to have the size of the last one sent.</summary>
    public const int MaxPdfPageSizes = 5_000;

    /// <summary>Response flag on the operation of a successful answer.</summary>
    public const ushort ResponseFlag = 0x8000;
    public const ushort ErrorResponse = 0xFFFF;

    public static async Task WriteFrameAsync(Stream stream, ushort operation, uint requestId, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), operation);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), requestId);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one frame; null at a clean end of stream before a header. Throws on any malformed or oversized frame.</summary>
    public static async Task<(ushort Operation, uint RequestId, byte[] Payload)?> ReadFrameAsync(Stream stream, int maxPayload, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        var read = await ReadAtLeastAsync(stream, header, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < HeaderSize)
        {
            throw new WorkerProtocolException("The message header was truncated.");
        }

        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic)
        {
            throw new WorkerProtocolException("The message does not start with the protocol marker.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
        if (version != Version)
        {
            throw new WorkerProtocolException($"Unsupported protocol version {version} (expected {Version}).");
        }

        var operation = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        var id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (length > (uint)maxPayload)
        {
            throw new WorkerProtocolException($"The message is larger than allowed ({length} bytes).");
        }

        var payload = new byte[length];
        if (await ReadAtLeastAsync(stream, payload, ct).ConfigureAwait(false) < length)
        {
            throw new WorkerProtocolException("The message was truncated.");
        }

        return (operation, id, payload);
    }

    private static async Task<int> ReadAtLeastAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    // ------------------------------------------------------------------ payload encoding

    public static byte[] EncodeRequest(WorkerRequest r)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(r.Handle);
        WriteString(w, r.Path);
        WriteString(w, r.Extension);
        w.Write(r.StorageKind);
        w.Write(r.Length);
        w.Write(r.LastWriteMs);
        w.Write(r.Format);
        w.Write(r.Category);
        WriteString(w, r.MimeType);
        w.Write(r.ExtensionMismatch);
        w.Write(r.MaxEdge);
        w.Write(r.MaxImageFileBytes);
        w.Write(r.MaxImageSourcePixels);
        w.Write(r.PreviewMaxEdge);
        w.Write(r.PreviewMaxPixels);
        w.Write(r.MaxAnimationBytes);
        w.Write(r.MaxAnimationFrames);
        w.Write(r.LargeThumbnailEdge);
        w.Write(r.OperationTimeoutMs);
        w.Write(r.ThumbnailTimeoutMs);
        WriteString(w, r.Password);
        w.Write(r.PageIndex);
        w.Write(r.Scale);
        w.Flush();
        return ms.ToArray();
    }

    public static WorkerRequest DecodeRequest(byte[] payload)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
            var request = new WorkerRequest
            {
                Handle = r.ReadInt64(),
                Path = ReadString(r, MaxPathChars * 4),
                Extension = ReadString(r, 128),
                StorageKind = r.ReadInt32(),
                Length = r.ReadInt64(),
                LastWriteMs = r.ReadInt64(),
                Format = r.ReadInt32(),
                Category = r.ReadInt32(),
                MimeType = ReadString(r, 256),
                ExtensionMismatch = r.ReadBoolean(),
                MaxEdge = r.ReadInt32(),
                MaxImageFileBytes = r.ReadInt64(),
                MaxImageSourcePixels = r.ReadInt64(),
                PreviewMaxEdge = r.ReadInt32(),
                PreviewMaxPixels = r.ReadInt64(),
                MaxAnimationBytes = r.ReadInt64(),
                MaxAnimationFrames = r.ReadInt32(),
                LargeThumbnailEdge = r.ReadInt32(),
                OperationTimeoutMs = r.ReadInt32(),
                ThumbnailTimeoutMs = r.ReadInt32(),
                Password = ReadString(r, 4096),
                PageIndex = r.ReadInt32(),
                Scale = r.ReadDouble(),
            };
            if (r.BaseStream.Position != payload.Length || request.MaxEdge is < 0 or > 16_384 || request.PreviewMaxEdge is < 1 or > 16_384
                || request.PreviewMaxPixels is < 1 or > 268_435_456 || request.OperationTimeoutMs is < 1 or > 600_000
                || request.ThumbnailTimeoutMs is < 1 or > 600_000 || request.MaxAnimationFrames is < 0 or > 100_000 || request.Length < 0
                || request.PageIndex < 0 || !double.IsFinite(request.Scale) || request.Scale is < 0 or > 64)
            {
                throw new WorkerProtocolException("The request has invalid fields.");
            }

            return request;
        }
        catch (EndOfStreamException ex)
        {
            throw new WorkerProtocolException("The request was truncated.", ex);
        }
    }

    public static byte[] EncodeResponse(WorkerResponse response)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        WriteString(w, response.Json);
        w.Write(response.Images.Count);
        foreach (var image in response.Images)
        {
            w.Write(image.Width);
            w.Write(image.Height);
            w.Write(image.DelayMs);
            w.Write(image.Pixels.Length);
            w.Write(image.Pixels);
        }

        w.Flush();
        return ms.ToArray();
    }

    /// <summary>
    /// Decodes a response and checks every buffer: dimensions positive, at most <paramref name="maxEdge"/> per side and
    /// <paramref name="maxPixels"/> per image (and <see cref="MaxAnimationPixels"/> in total), length exactly width × height × 4.
    /// </summary>
    public static WorkerResponse DecodeResponse(byte[] payload, int maxEdge, long maxPixels)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
            var json = ReadString(r, MaxJsonBytes);
            var count = r.ReadInt32();
            if (count is < 0 or > MaxImages)
            {
                throw new WorkerProtocolException("The response declares an invalid number of images.");
            }

            var images = new List<WorkerImage>(count);
            long total = 0;
            for (var i = 0; i < count; i++)
            {
                var width = r.ReadInt32();
                var height = r.ReadInt32();
                var delay = r.ReadInt32();
                var length = r.ReadInt32();
                if (width < 1 || height < 1 || width > maxEdge || height > maxEdge || (long)width * height > maxPixels
                    || length != (long)width * height * 4 || delay is < 0 or > 65_535)
                {
                    throw new WorkerProtocolException("The response contains an image with impossible dimensions.");
                }

                total += (long)width * height;
                if (total > Math.Max(maxPixels, MaxAnimationPixels))
                {
                    throw new WorkerProtocolException("The response contains more pixels than allowed.");
                }

                var pixels = r.ReadBytes(length);
                if (pixels.Length != length)
                {
                    throw new WorkerProtocolException("The response was truncated.");
                }

                images.Add(new WorkerImage(width, height, delay, pixels));
            }

            if (r.BaseStream.Position != payload.Length)
            {
                throw new WorkerProtocolException("The response has trailing data.");
            }

            return new WorkerResponse(json, images);
        }
        catch (EndOfStreamException ex)
        {
            throw new WorkerProtocolException("The response was truncated.", ex);
        }
    }

    public static byte[] EncodeError(PreviewFailure failure, string message)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write((int)failure);
        WriteString(w, message.Length > 512 ? message[..512] : message);
        w.Flush();
        return ms.ToArray();
    }

    public static (PreviewFailure Failure, string Message) DecodeError(byte[] payload)
    {
        try
        {
            using var r = new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
            var failure = (PreviewFailure)r.ReadInt32();
            var message = ReadString(r, 4096);
            return (Enum.IsDefined(failure) ? failure : PreviewFailure.Corrupt, message);
        }
        catch (EndOfStreamException ex)
        {
            throw new WorkerProtocolException("The error message was truncated.", ex);
        }
    }

    public static byte[] EncodeHello(int processId)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload, Version);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), processId);
        return payload;
    }

    private static void WriteString(BinaryWriter w, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    private static string ReadString(BinaryReader r, int maxBytes)
    {
        var length = r.ReadInt32();
        if (length < 0 || length > maxBytes)
        {
            throw new WorkerProtocolException("A text field is longer than allowed.");
        }

        var bytes = r.ReadBytes(length);
        if (bytes.Length != length)
        {
            throw new EndOfStreamException();
        }

        return Encoding.UTF8.GetString(bytes);
    }
}
