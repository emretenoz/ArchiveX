using System.Buffers.Binary;
using System.Text.Json;

namespace ArchiveX.Infrastructure.Sync.Lan;

/// <summary>The complete allowlist of LAN protocol messages (ADR-124). Anything else ends the connection.</summary>
internal enum FrameType : byte
{
    Hello = 1,
    HelloReply = 2,
    PairCommit = 10,
    PairNonce = 11,
    PairReveal = 12,
    PairConfirm = 13,
    MetaOffer = 20,
    MetaReply = 21,
    MetaChunk = 22,
    MetaDone = 23,
    MetaResult = 24,
    TransferOffer = 30,
    TransferDecision = 31,
    FileChunk = 32,
    FileDone = 33,
    FileResult = 34,
    TransferDone = 35,
    Error = 90,
}

internal sealed class LanProtocolException : Exception
{
    public LanProtocolException(string message)
        : base(message)
    {
    }

    public LanProtocolException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public LanProtocolException()
    {
    }
}

/// <summary>
/// Length-prefixed frames inside the TLS stream: <c>[u32 big-endian length][u8 type][payload]</c>. Control payloads are small JSON
/// objects parsed strictly into plain data (never into CLR types chosen by the sender); chunk payloads are raw bytes. Every read is
/// bounded by <see cref="MaxFrame"/> and by a timeout.
/// </summary>
internal sealed class LanFrames : IDisposable
{
    public const int ChunkSize = 256 * 1024;
    public const int MaxControl = 256 * 1024;
    public const int MaxFrame = ChunkSize + 64;

    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 8 };

    private readonly Stream _stream;
    private readonly byte[] _header = new byte[5];
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public LanFrames(Stream stream) => _stream = stream;

    public void Dispose() => _writeGate.Dispose();

    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public long BytesRead { get; private set; }

    public async Task WriteAsync(FrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length > MaxFrame - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        await _writeGate.WaitAsync(ct);
        try
        {
            var header = new byte[5];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)(payload.Length + 1));
            header[4] = (byte)type;
            await _stream.WriteAsync(header, ct);
            if (payload.Length > 0)
            {
                await _stream.WriteAsync(payload, ct);
            }

            await _stream.FlushAsync(ct);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task WriteJsonAsync(FrameType type, object payload, CancellationToken ct) =>
        WriteAsync(type, JsonSerializer.SerializeToUtf8Bytes(payload), ct);

    /// <summary>Reads one frame. Throws <see cref="LanProtocolException"/> for an unknown type or an oversized frame.</summary>
    public async Task<(FrameType Type, byte[] Payload)> ReadAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ReadTimeout);
        try
        {
            await _stream.ReadExactlyAsync(_header, timeout.Token);
            var length = BinaryPrimitives.ReadUInt32BigEndian(_header);
            if (length < 1 || length > MaxFrame)
            {
                throw new LanProtocolException($"A frame of {length} bytes is outside the allowed size.");
            }

            var type = (FrameType)_header[4];
            if (!Enum.IsDefined(type))
            {
                throw new LanProtocolException($"Message type {(byte)type} is not part of the protocol.");
            }

            var payload = new byte[length - 1];
            if (payload.Length > MaxControl && type is not (FrameType.MetaChunk or FrameType.FileChunk))
            {
                throw new LanProtocolException("A control message is larger than allowed.");
            }

            await _stream.ReadExactlyAsync(payload, timeout.Token);
            BytesRead += length + 4;
            return (type, payload);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The other device did not answer in time.");
        }
        catch (EndOfStreamException ex)
        {
            throw new IOException("The other device closed the connection.", ex);
        }
    }

    /// <summary>Reads a frame that must be of <paramref name="expected"/> type; an Error frame becomes an exception with its reason.</summary>
    public async Task<JsonElement> ExpectJsonAsync(FrameType expected, CancellationToken ct)
    {
        var (type, payload) = await ReadAsync(ct);
        if (type == FrameType.Error)
        {
            throw new LanProtocolException(ErrorText(payload));
        }

        if (type != expected)
        {
            throw new LanProtocolException($"Expected {expected}, received {type}.");
        }

        return Parse(payload);
    }

    public static JsonElement Parse(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload, JsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new LanProtocolException("A control message is not an object.");
            }

            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new LanProtocolException("A control message is not valid JSON.", ex);
        }
    }

    public static string ErrorText(byte[] payload)
    {
        try
        {
            var e = Parse(payload);
            return Str(e, "reason", 500) ?? "The other device reported an error.";
        }
        catch (LanProtocolException)
        {
            return "The other device reported an error.";
        }
    }

    public static string? Str(JsonElement e, string name, int max)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (v.ValueKind != JsonValueKind.String || v.GetString()!.Length > max)
        {
            throw new LanProtocolException($"'{name}' is invalid.");
        }

        return v.GetString();
    }

    public static string ReqStr(JsonElement e, string name, int max) => Str(e, name, max) ?? throw new LanProtocolException($"'{name}' is missing.");

    public static long ReqLong(JsonElement e, string name, long min, long max)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n) || n < min || n > max)
        {
            throw new LanProtocolException($"'{name}' is missing or out of range.");
        }

        return n;
    }

    public static bool ReqBool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new LanProtocolException($"'{name}' is missing.");
        }

        return v.GetBoolean();
    }

    public static Guid ReqId(JsonElement e, string name) =>
        Guid.TryParseExact(ReqStr(e, name, 36), "D", out var id) && id != Guid.Empty ? id : throw new LanProtocolException($"'{name}' is not an id.");

    public static string ReqHex(JsonElement e, string name, int length)
    {
        var text = ReqStr(e, name, length);
        return text.Length == length && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? text : throw new LanProtocolException($"'{name}' is not valid.");
    }
}
