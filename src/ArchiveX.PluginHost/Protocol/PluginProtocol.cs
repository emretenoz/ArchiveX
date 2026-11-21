using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

// Phase 17 plugin host protocol v1 (docs/PLUGIN_SECURITY.md §6, ADR-131). This file is compiled into both ArchiveX.PluginHost (the
// restricted process) and ArchiveX.Infrastructure (the ArchiveX side, which treats everything it reads as untrusted).
namespace ArchiveX.Plugins.Protocol;

/// <summary>Closed set of operations. Anything else is refused before its payload is read.</summary>
internal enum PluginOperation : ushort
{
    Hello = 1,
    Initialize = 2,
    Classify = 3,
    ExportBegin = 4,
    ExportItems = 5,
    ExportEnd = 6,
    Cancel = 7,
    Shutdown = 8,
}

/// <summary>Why the host answered with an error instead of a result.</summary>
internal enum PluginErrorCode
{
    /// <summary>The plugin threw (message cleaned, type name kept).</summary>
    PluginFailed = 1,

    /// <summary>The call was cancelled (Cancel frame or host deadline).</summary>
    Cancelled = 2,

    /// <summary>The entry assembly or type could not be loaded or does not implement what the manifest declares.</summary>
    LoadFailed = 3,

    /// <summary>The request was not valid in the session's state (for example a call before Initialize).</summary>
    InvalidRequest = 4,
}

internal readonly record struct PluginFrame(PluginOperation Operation, uint RequestId, byte[] Payload);

/// <summary>Frame: magic <c>AXPH</c>, version (u16), operation (u16), request id (u32), length (u32), JSON payload.</summary>
internal static class PluginFrames
{
    public const ushort Version = 1;
    public const ushort ResponseFlag = 0x8000;
    public const ushort ErrorResponse = 0xFFFF;
    public const int HeaderSize = 16;

    /// <summary>Largest request ArchiveX sends (500 items with tags fit easily).</summary>
    public const int MaxRequest = 16 * 1024 * 1024;

    /// <summary>Largest answer ArchiveX reads; a larger announced length ends the host before the payload is read.</summary>
    public const int MaxResponse = 32 * 1024 * 1024;

    private static ReadOnlySpan<byte> Magic => "AXPH"u8;

    public static async Task WriteAsync(Stream stream, ushort operation, uint requestId, byte[] payload, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), operation);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), requestId);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one frame; null at a clean end of stream. Throws <see cref="InvalidDataException"/> on any violation.</summary>
    public static async Task<(ushort Operation, uint RequestId, byte[] Payload)?> ReadAsync(Stream stream, int maxPayload, Func<ushort, bool> operationAllowed, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        var read = await ReadFullyAsync(stream, header, ct).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < HeaderSize || !header.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("Bad frame header.");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)) != Version)
        {
            throw new InvalidDataException("Unsupported protocol version.");
        }

        var operation = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        if (!operationAllowed(operation))
        {
            throw new InvalidDataException("Unsupported operation.");
        }

        var id = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
        if (length > (uint)maxPayload)
        {
            throw new InvalidDataException("Frame too large.");
        }

        var payload = new byte[length];
        if (length > 0 && await ReadFullyAsync(stream, payload, ct).ConfigureAwait(false) != length)
        {
            throw new InvalidDataException("Truncated frame.");
        }

        return (operation, id, payload);
    }

    private static async Task<int> ReadFullyAsync(Stream stream, byte[] buffer, CancellationToken ct)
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

    public static byte[] Hello(int processId)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload, Version);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), processId);
        return payload;
    }

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, typeof(T), PluginJson.Default);

    /// <summary>Bounded JSON: depth 8, fixed DTO types only (no polymorphism, no type names).</summary>
    public static T Deserialize<T>(byte[] payload)
        where T : class =>
        JsonSerializer.Deserialize(payload, typeof(T), PluginJson.Default) as T ?? throw new InvalidDataException("Empty JSON payload.");
}

internal sealed record InitializeRequest(
    string PluginId,
    string PluginVersion,
    string HostContract,
    string PluginDirectory,
    string EntryAssembly,
    string EntryType,
    string DataDirectory,
    string[] Granted,
    string[] Extensions);

internal sealed record ItemDto(Guid Id, string Name, string Extension, string Kind, long Size, long AddedUtcMs, long ModifiedUtcMs, bool Favorite, string[]? Tags);

internal sealed record ItemsRequest(ItemDto[] Items);

internal sealed record ExportBeginRequest(long ItemCount, long CreatedUtcMs, bool IncludesTags);

internal sealed record EmptyMessage();

internal sealed record CancelRequest(uint Target);

internal sealed record LabelsDto(Guid Id, string[] Labels);

internal sealed record ClassifyResponse(LabelsDto[] Results);

internal sealed record TextResponse(string Text);

internal sealed record ErrorResponse(PluginErrorCode Code, string? ExceptionType, string? Message);

[JsonSourceGenerationOptions(MaxDepth = 8, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(InitializeRequest))]
[JsonSerializable(typeof(ItemsRequest))]
[JsonSerializable(typeof(ExportBeginRequest))]
[JsonSerializable(typeof(EmptyMessage))]
[JsonSerializable(typeof(CancelRequest))]
[JsonSerializable(typeof(ClassifyResponse))]
[JsonSerializable(typeof(TextResponse))]
[JsonSerializable(typeof(ErrorResponse))]
internal sealed partial class PluginJson : JsonSerializerContext
{
}
