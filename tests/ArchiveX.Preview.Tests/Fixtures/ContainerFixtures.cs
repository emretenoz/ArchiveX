using System.Buffers.Binary;
using System.Text;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>
/// Phase 13.2 containers built byte by byte: Matroska/WebM (EBML), ASF (WMV/WMA) headers and HEIF item metadata. Only the
/// structures the readers walk are written; there is no playable stream (Media Foundation then fails and only tags are recorded).
/// </summary>
internal static class ContainerFixtures
{
    // ------------------------------------------------------------------ EBML / Matroska

    /// <summary>An EBML element with an 8-byte size field (the ID bytes include their length marker).</summary>
    public static byte[] El(uint id, params byte[][] children)
    {
        var body = children.SelectMany(c => c).ToArray();
        return [.. IdBytes(id), 0x01, .. BigEndian((ulong)body.Length)[1..], .. body];
    }

    /// <summary>An element whose size says "unknown" (live streams, some muxers' segments and clusters).</summary>
    public static byte[] UnknownSize(uint id, params byte[][] children) =>
        [.. IdBytes(id), 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, .. children.SelectMany(c => c)];

    public static byte[] Uint(uint id, ulong value) => El(id, BigEndian(value).SkipWhile((b, i) => b == 0 && i < 7).ToArray());

    public static byte[] Str(uint id, string value) => El(id, Encoding.UTF8.GetBytes(value));

    public static byte[] Float(uint id, double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        return El(id, bytes);
    }

    public static byte[] Date(uint id, DateTime utc) =>
        El(id, BigEndian((ulong)((utc - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks * 100)));

    public static byte[] EbmlHeader(string docType = "matroska") => El(0x1A45DFA3, Uint(0x4286, 1), Str(0x4282, docType), Uint(0x4287, 4));

    public static byte[] SimpleTag(string name, string value) => El(0x67C8, Str(0x45A3, name), Str(0x4487, value));

    public static byte[] TagAt(ulong level, params byte[][] simpleTags) => El(0x7373, [El(0x63C0, Uint(0x68CA, level)), .. simpleTags]);

    public static byte[] VideoTrack(string codec, ulong width, ulong height) =>
        El(0xAE, Uint(0xD7, 1), Uint(0x83, 1), Str(0x86, codec), El(0xE0, Uint(0xB0, width), Uint(0xBA, height)));

    public static byte[] AudioTrack(string codec, double rate, ulong channels) =>
        El(0xAE, Uint(0xD7, 2), Uint(0x83, 2), Str(0x86, codec), El(0xE1, Float(0xB5, rate), Uint(0x9F, channels)));

    /// <summary>A cluster of filler bytes standing for media data.</summary>
    public static byte[] Cluster(int bytes) => El(0x1F43B675, Uint(0xE7, 0), El(0xA3, new byte[bytes]));

    /// <summary>
    /// EBML header + segment. With <paramref name="tagsAfterClusters"/> the Tags element follows the clusters and is reachable only
    /// through the SeekHead (as most muxers write it).
    /// </summary>
    public static byte[] Matroska(byte[] info, byte[] tracks, byte[] tags, bool tagsAfterClusters, string docType = "matroska", int clusterBytes = 4096)
    {
        byte[] Seek(uint id, long position) => El(0x4DBB, El(0x53AB, IdBytes(id)), El(0x53AC, BigEndian((ulong)position))); // fixed 8 bytes

        // The SeekHead's size does not depend on the positions (8-byte size fields everywhere), so lay out twice.
        byte[] Layout(long tagsPosition)
        {
            var seekHead = El(0x114D9B74, Seek(0x1254C367, tagsPosition));
            return tagsAfterClusters
                ? [.. seekHead, .. info, .. tracks, .. Cluster(clusterBytes), .. Cluster(clusterBytes), .. tags]
                : [.. seekHead, .. info, .. tracks, .. tags, .. Cluster(clusterBytes)];
        }

        var first = Layout(0);
        var tagsAt = first.Length - (tagsAfterClusters ? tags.Length : tags.Length + Cluster(clusterBytes).Length);
        return [.. EbmlHeader(docType), .. El(0x18538067, Layout(tagsAt))];
    }

    // ------------------------------------------------------------------ ASF

    public static readonly Guid AsfHeader = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");

    public static byte[] AsfObject(Guid id, byte[] body) => [.. id.ToByteArray(), .. LittleEndian((ulong)(body.Length + 24)), .. body];

    public static byte[] AsfFileProperties(TimeSpan play, ulong prerollMs, DateTime? createdUtc, bool broadcast = false)
    {
        var body = new byte[80];
        Guid.NewGuid().ToByteArray().CopyTo(body, 0);
        BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(24), createdUtc?.ToFileTimeUtc() ?? 0);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(40), (ulong)play.Ticks + (prerollMs * 10_000));
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), (ulong)play.Ticks);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(56), prerollMs);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(64), broadcast ? 1u : 2u);
        return AsfObject(new Guid("8CABDCA1-A947-11CF-8EE4-00C00C205365"), body);
    }

    public static byte[] AsfStream(bool video)
    {
        var body = new byte[54];
        (video ? new Guid("BC19EFC0-5B4D-11CF-A8FD-00805F5C442B") : new Guid("F8699E40-5B4D-11CF-A8FD-00805F5C442B")).ToByteArray().CopyTo(body, 0);
        return AsfObject(new Guid("B7DC0791-A9B7-11CF-8EE6-00C00C205365"), body);
    }

    public static byte[] AsfContent(string title, string author)
    {
        var t = Utf16Z(title);
        var a = Utf16Z(author);
        return AsfObject(new Guid("75B22633-668E-11CF-A6D9-00AA0062CE6C"),
            [.. LittleEndian16(t.Length), .. LittleEndian16(a.Length), 0, 0, 0, 0, 0, 0, .. t, .. a]);
    }

    /// <summary>Extended content descriptors: string values (type 0) or DWORD values (type 3) or binary (type 1).</summary>
    public static byte[] AsfExtended(params (string Name, object Value)[] items)
    {
        var body = new List<byte>(LittleEndian16(items.Length));
        foreach (var (name, value) in items)
        {
            var n = Utf16Z(name);
            var (type, v) = value switch
            {
                string s => ((ushort)0, Utf16Z(s)),
                uint u => ((ushort)3, LittleEndian32(u)),
                byte[] raw => ((ushort)1, raw),
                _ => throw new ArgumentException("value type"),
            };
            body.AddRange([.. LittleEndian16(n.Length), .. n, .. LittleEndian16(type), .. LittleEndian16(v.Length), .. v]);
        }

        return AsfObject(new Guid("D2D0A440-E307-11D2-97F0-00A0C95EA850"), [.. body]);
    }

    public static byte[] Asf(params byte[][] objects)
    {
        var children = objects.SelectMany(o => o).ToArray();
        byte[] header = [.. AsfHeader.ToByteArray(), .. LittleEndian((ulong)(30 + children.Length)), .. LittleEndian32((uint)objects.Length), 1, 2, .. children];
        // A data object follows the header; its content is not read.
        return [.. header, .. new Guid("75B22636-668E-11CF-A6D9-00AA0062CE6C").ToByteArray(), .. LittleEndian(50UL), .. new byte[26]];
    }

    // ------------------------------------------------------------------ HEIF

    /// <summary>
    /// ftyp + meta (hdlr, iinf, iloc, optional idat) + mdat. Item 1 is the picture ('hvc1'), item 2 EXIF, item 3 XMP (when given).
    /// EXIF and XMP bytes live in mdat (file offsets, iloc version 0) or, with <paramref name="inIdat"/>, inside idat (iloc version 1,
    /// construction method 1).
    /// </summary>
    public static byte[] Heif(byte[] tiff, string? xmp = null, bool inIdat = false, string brand = "heic", bool exifPrefix = true)
    {
        byte[] exifItem = exifPrefix ? [0, 0, 0, 6, .. "Exif\0\0"u8.ToArray(), .. tiff] : [0, 0, 0, 0, .. tiff];
        var xmpItem = xmp is null ? [] : Encoding.UTF8.GetBytes(xmp);
        var ftyp = MediaFixtures.Box("ftyp", [.. Encoding.Latin1.GetBytes(brand), 0, 0, 0, 0, .. Encoding.Latin1.GetBytes("mif1" + brand)]);

        byte[] Infe(ushort id, string type, string? contentType = null) =>
            MediaFixtures.FullBox("infe", 2, [.. BigEndian16(id), 0, 0, .. Encoding.Latin1.GetBytes(type), 0, .. (contentType is null ? Array.Empty<byte>() : [.. Encoding.ASCII.GetBytes(contentType), (byte)0])]);

        var infos = new List<byte[]> { Infe(1, "hvc1"), Infe(2, "Exif") };
        if (xmp is not null)
        {
            infos.Add(Infe(3, "mime", "application/rdf+xml"));
        }

        var iinf = MediaFixtures.FullBox("iinf", 0, [.. BigEndian16(infos.Count), .. infos.SelectMany(i => i)]);
        var hdlr = MediaFixtures.Hdlr("pict");

        byte[] Iloc(long exifOffset, long xmpOffset)
        {
            var entries = new List<byte>();
            void Item(ushort id, long offset, int length)
            {
                entries.AddRange(BigEndian16(id));
                if (inIdat)
                {
                    entries.AddRange(BigEndian16(1)); // construction method 1: idat
                }

                entries.AddRange([0, 0]); // data reference index
                entries.AddRange(BigEndian16(1)); // one extent
                entries.AddRange(BigEndian32((uint)offset));
                entries.AddRange(BigEndian32((uint)length));
            }

            Item(2, exifOffset, exifItem.Length);
            if (xmp is not null)
            {
                Item(3, xmpOffset, xmpItem.Length);
            }

            // offset_size 4, length_size 4, base_offset_size 0, index_size 0
            return MediaFixtures.FullBox("iloc", inIdat ? (byte)1 : (byte)0, [0x44, 0x00, .. BigEndian16(xmp is null ? 1 : 2), .. entries]);
        }

        byte[] Meta(long exifOffset, long xmpOffset) =>
            MediaFixtures.FullBox("meta", 0, [.. hdlr, .. iinf, .. Iloc(exifOffset, xmpOffset), .. inIdat ? MediaFixtures.Box("idat", [.. exifItem, .. xmpItem]) : []]);

        if (inIdat)
        {
            return [.. ftyp, .. Meta(0, exifItem.Length), .. MediaFixtures.Box("mdat", new byte[64])];
        }

        var metaLength = Meta(0, 0).Length;
        var mdatData = ftyp.Length + metaLength + 8;
        return [.. ftyp, .. Meta(mdatData, mdatData + exifItem.Length), .. MediaFixtures.Box("mdat", [.. exifItem, .. xmpItem, .. new byte[64]])];
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] IdBytes(uint id) => id switch
    {
        <= 0xFF => [(byte)id],
        <= 0xFFFF => [(byte)(id >> 8), (byte)id],
        <= 0xFFFFFF => [(byte)(id >> 16), (byte)(id >> 8), (byte)id],
        _ => [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id],
    };

    private static byte[] BigEndian(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] BigEndian16(int value) => [(byte)(value >> 8), (byte)value];

    private static byte[] BigEndian32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] LittleEndian(ulong value) => BitConverter.GetBytes(value);

    private static byte[] LittleEndian32(uint value) => BitConverter.GetBytes(value);

    private static byte[] LittleEndian16(int value) => [(byte)value, (byte)(value >> 8)];

    private static byte[] Utf16Z(string value) => [.. Encoding.Unicode.GetBytes(value), 0, 0];
}
