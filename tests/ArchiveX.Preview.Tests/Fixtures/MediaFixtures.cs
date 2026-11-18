using System.Buffers.Binary;
using System.Text;

namespace ArchiveX.Preview.Tests.Fixtures;

/// <summary>
/// Byte-exact synthetic media metadata for Phase 13 tests: TIFF/EXIF blocks (with GPS), JPEG segments, ID3v2 tags, FLAC and Ogg
/// headers, MP4 boxes and RIFF INFO lists. Everything is generated here; no real personal file is used.
/// </summary>
internal static class MediaFixtures
{
    // ------------------------------------------------------------------ TIFF / EXIF

    internal sealed record TiffEntry(ushort Tag, ushort Type, int Count, byte[] Data);

    public static TiffEntry Ascii(ushort tag, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + "\0");
        return new TiffEntry(tag, 2, bytes.Length, bytes);
    }

    public static TiffEntry Short(ushort tag, ushort value) => new(tag, 3, 1, BitConverter.GetBytes(value));

    public static TiffEntry Long(ushort tag, uint value) => new(tag, 4, 1, BitConverter.GetBytes(value));

    public static TiffEntry Byte(ushort tag, byte value) => new(tag, 1, 1, [value]);

    public static TiffEntry Rational(ushort tag, params (uint Num, uint Den)[] values)
    {
        var data = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 8), values[i].Num);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 8 + 4), values[i].Den);
        }

        return new TiffEntry(tag, 5, values.Length, data);
    }

    /// <summary>A little-endian TIFF block: IFD0, optional EXIF and GPS IFDs (pointers added automatically), then the value area.</summary>
    public static byte[] Tiff(IReadOnlyList<TiffEntry> ifd0, IReadOnlyList<TiffEntry>? exif = null, IReadOnlyList<TiffEntry>? gps = null)
    {
        var first = ifd0.ToList();
        if (exif is not null)
        {
            first.Add(Long(0x8769, 0));
        }

        if (gps is not null)
        {
            first.Add(Long(0x8825, 0));
        }

        static int Size(int entries) => 2 + entries * 12 + 4;
        var ifd0At = 8;
        var exifAt = ifd0At + Size(first.Count);
        var gpsAt = exifAt + (exif is null ? 0 : Size(exif.Count));
        var dataAt = gpsAt + (gps is null ? 0 : Size(gps.Count));

        using var data = new MemoryStream();
        byte[] Ifd(List<TiffEntry> entries)
        {
            var ifd = new byte[Size(entries.Count)];
            BinaryPrimitives.WriteUInt16LittleEndian(ifd, (ushort)entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var at = 2 + i * 12;
                BinaryPrimitives.WriteUInt16LittleEndian(ifd.AsSpan(at), e.Tag);
                BinaryPrimitives.WriteUInt16LittleEndian(ifd.AsSpan(at + 2), e.Type);
                BinaryPrimitives.WriteUInt32LittleEndian(ifd.AsSpan(at + 4), (uint)e.Count);
                var value = e.Tag == 0x8769 ? BitConverter.GetBytes((uint)exifAt) : e.Tag == 0x8825 ? BitConverter.GetBytes((uint)gpsAt) : e.Data;
                if (value.Length <= 4)
                {
                    value.CopyTo(ifd.AsSpan(at + 8));
                }
                else
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(ifd.AsSpan(at + 8), (uint)(dataAt + data.Length));
                    data.Write(value);
                    if (data.Length % 2 == 1)
                    {
                        data.WriteByte(0);
                    }
                }
            }

            return ifd;
        }

        var ifd0Bytes = Ifd(first);
        var exifBytes = exif is null ? [] : Ifd(exif.ToList());
        var gpsBytes = gps is null ? [] : Ifd(gps.ToList());
        using var tiff = new MemoryStream();
        tiff.Write("II*\0"u8);
        tiff.Write(BitConverter.GetBytes((uint)ifd0At));
        tiff.Write(ifd0Bytes);
        tiff.Write(exifBytes);
        tiff.Write(gpsBytes);
        tiff.Write(data.ToArray());
        return tiff.ToArray();
    }

    /// <summary>A camera-like EXIF block: make/model, orientation, capture time with offset and sub-seconds, exposure, lens and GPS.</summary>
    public static byte[] CameraExif(ushort orientation = 1, string taken = "2024:05:01 10:20:30", string? offset = "+02:00", string? subSec = null,
        string make = "ArchiveX Test Cam", string model = "Model Ü-1", (double Lat, double Lon)? gps = null)
    {
        var exif = new List<TiffEntry>
        {
            Rational(0x829A, (1, 250)),
            Rational(0x829D, (28, 10)),
            Short(0x8827, 400),
            Ascii(0x9003, taken),
            Rational(0x920A, (50, 1)),
            Short(0xA405, 75),
            Ascii(0xA433, "Lens Co"),
            Ascii(0xA434, "Lens Co 50mm F1.8"),
        };
        if (offset is not null)
        {
            exif.Add(Ascii(0x9011, offset));
        }

        if (subSec is not null)
        {
            exif.Add(Ascii(0x9291, subSec));
        }

        List<TiffEntry>? gpsEntries = null;
        if (gps is { } g)
        {
            gpsEntries =
            [
                Ascii(1, g.Lat >= 0 ? "N" : "S"),
                Rational(2, Dms(Math.Abs(g.Lat))),
                Ascii(3, g.Lon >= 0 ? "E" : "W"),
                Rational(4, Dms(Math.Abs(g.Lon))),
                Byte(5, 0),
                Rational(6, (1234, 10)),
            ];
        }

        return Tiff([Ascii(0x010F, make), Ascii(0x0110, model), Short(0x0112, orientation)], exif, gpsEntries);
    }

    private static (uint, uint)[] Dms(double degrees)
    {
        var d = Math.Floor(degrees);
        var m = Math.Floor((degrees - d) * 60);
        var s = (degrees - d - m / 60) * 3600;
        return [((uint)d, 1), ((uint)m, 1), ((uint)Math.Round(s * 1000), 1000)];
    }

    // ------------------------------------------------------------------ JPEG segments

    public static byte[] App1Exif(byte[] tiff) => Segment(0xE1, [.. "Exif\0\0"u8.ToArray(), .. tiff]);

    public static byte[] App1Xmp(string xml) => Segment(0xE1, [.. Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0"), .. Encoding.UTF8.GetBytes(xml)]);

    public static byte[] App13Iptc(params (byte Dataset, string Value)[] values)
    {
        using var iim = new MemoryStream();
        iim.Write([0x1C, 1, 90, 0, 3, 0x1B, 0x25, 0x47]); // UTF-8
        foreach (var (dataset, value) in values)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            iim.Write([0x1C, 2, dataset, (byte)(bytes.Length >> 8), (byte)bytes.Length]);
            iim.Write(bytes);
        }

        var resource = iim.ToArray();
        using var ps = new MemoryStream();
        ps.Write(Encoding.ASCII.GetBytes("Photoshop 3.0\0"));
        ps.Write("8BIM"u8);
        ps.Write([0x04, 0x04, 0, 0]); // id 0x0404, empty Pascal name (padded)
        ps.Write([(byte)(resource.Length >> 24), (byte)(resource.Length >> 16), (byte)(resource.Length >> 8), (byte)resource.Length]);
        ps.Write(resource);
        if (resource.Length % 2 == 1)
        {
            ps.WriteByte(0);
        }

        return Segment(0xED, ps.ToArray());
    }

    public static byte[] Segment(byte marker, byte[] payload)
    {
        var length = payload.Length + 2;
        return [0xFF, marker, (byte)(length >> 8), (byte)length, .. payload];
    }

    /// <summary>Inserts segments right after SOI (they come before anything the encoder wrote, so they are read first).</summary>
    public static byte[] InsertAfterSoi(byte[] jpeg, params byte[][] segments)
    {
        if (jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new ArgumentException("Not a JPEG.", nameof(jpeg));
        }

        return [0xFF, 0xD8, .. segments.SelectMany(s => s), .. jpeg[2..]];
    }

    // ------------------------------------------------------------------ ID3v2 / MP3

    public static byte[] TextFrame(string id, string text, byte encoding = 3, int version = 4)
    {
        var body = encoding switch
        {
            0 => Encoding.Latin1.GetBytes(text),
            1 => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)],
            2 => Encoding.BigEndianUnicode.GetBytes(text),
            _ => Encoding.UTF8.GetBytes(text),
        };
        return Frame(id, [encoding, .. body], version);
    }

    public static byte[] PictureFrame(byte[] image, string mime = "image/png", int version = 4) =>
        Frame("APIC", [0, .. Encoding.ASCII.GetBytes(mime + "\0"), 3, 0, .. image], version);

    public static byte[] Frame(string id, byte[] body, int version = 4)
    {
        var size = version == 4 ? Synchsafe(body.Length) : BigEndian(body.Length);
        return [.. Encoding.ASCII.GetBytes(id), .. size, 0, 0, .. body];
    }

    public static byte[] Id3v2(int version, params byte[][] frames)
    {
        var body = frames.SelectMany(f => f).Concat(new byte[64]).ToArray(); // + padding
        return [.. "ID3"u8.ToArray(), (byte)version, 0, 0, .. Synchsafe(body.Length), .. body];
    }

    /// <summary>MPEG-1 Layer III frame headers (128 kbit/s, 44.1 kHz) with silent payloads: enough for type detection.</summary>
    public static byte[] MpegFrames(int count)
    {
        var frame = new byte[417];
        frame[0] = 0xFF;
        frame[1] = 0xFB;
        frame[2] = 0x90;
        frame[3] = 0x64;
        return Enumerable.Repeat(frame, count).SelectMany(f => f).ToArray();
    }

    public static byte[] Id3v1(string title, string artist, string album, string year, byte track, byte genre)
    {
        var tag = new byte[128];
        "TAG"u8.CopyTo(tag);
        Encoding.Latin1.GetBytes(title).AsSpan(0, Math.Min(30, title.Length)).CopyTo(tag.AsSpan(3));
        Encoding.Latin1.GetBytes(artist).AsSpan(0, Math.Min(30, artist.Length)).CopyTo(tag.AsSpan(33));
        Encoding.Latin1.GetBytes(album).AsSpan(0, Math.Min(30, album.Length)).CopyTo(tag.AsSpan(63));
        Encoding.Latin1.GetBytes(year).CopyTo(tag.AsSpan(93));
        tag[125] = 0;
        tag[126] = track;
        tag[127] = genre;
        return tag;
    }

    private static byte[] Synchsafe(int value) => [(byte)((value >> 21) & 0x7F), (byte)((value >> 14) & 0x7F), (byte)((value >> 7) & 0x7F), (byte)(value & 0x7F)];

    private static byte[] BigEndian(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    // ------------------------------------------------------------------ Vorbis comments, FLAC, Ogg

    public static byte[] VorbisComments(params string[] entries)
    {
        using var ms = new MemoryStream();
        var vendor = Encoding.UTF8.GetBytes("ArchiveX tests");
        ms.Write(BitConverter.GetBytes((uint)vendor.Length));
        ms.Write(vendor);
        ms.Write(BitConverter.GetBytes((uint)entries.Length));
        foreach (var e in entries)
        {
            var b = Encoding.UTF8.GetBytes(e);
            ms.Write(BitConverter.GetBytes((uint)b.Length));
            ms.Write(b);
        }

        return ms.ToArray();
    }

    /// <summary>"fLaC" + STREAMINFO (sample rate, channels, total samples) + VORBIS_COMMENT + optional PICTURE; no audio frames.</summary>
    public static byte[] Flac(int sampleRate, int channels, long totalSamples, byte[] comments, byte[]? picture = null)
    {
        var info = new byte[34];
        info[10] = (byte)(sampleRate >> 12);
        info[11] = (byte)(sampleRate >> 4);
        info[12] = (byte)(((sampleRate & 0x0F) << 4) | ((channels - 1) << 1) | ((16 - 1) >> 4));
        info[13] = (byte)((((16 - 1) & 0x0F) << 4) | (int)((totalSamples >> 32) & 0x0F));
        BinaryPrimitives.WriteUInt32BigEndian(info.AsSpan(14), (uint)totalSamples);

        using var ms = new MemoryStream();
        ms.Write("fLaC"u8);
        Block(0, info, last: false);
        Block(4, comments, last: picture is null);
        if (picture is not null)
        {
            using var pic = new MemoryStream();
            var mime = Encoding.ASCII.GetBytes("image/png");
            pic.Write(BigEndian(3));
            pic.Write(BigEndian(mime.Length));
            pic.Write(mime);
            pic.Write(BigEndian(0));
            pic.Write(new byte[16]);
            pic.Write(BigEndian(picture.Length));
            pic.Write(picture);
            Block(6, pic.ToArray(), last: true);
        }

        return ms.ToArray();

        void Block(int type, byte[] data, bool last)
        {
            ms.WriteByte((byte)((last ? 0x80 : 0) | type));
            ms.Write([(byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
            ms.Write(data);
        }
    }

    /// <summary>An Ogg Vorbis stream: identification and comment packets on their own pages, a last page with the granule position.</summary>
    public static byte[] OggVorbis(int sampleRate, int channels, long totalSamples, byte[] comments)
    {
        var id = new byte[30];
        id[0] = 1;
        "vorbis"u8.CopyTo(id.AsSpan(1));
        id[11] = (byte)channels;
        BinaryPrimitives.WriteUInt32LittleEndian(id.AsSpan(12), (uint)sampleRate);
        byte[] comment = [3, .. "vorbis"u8.ToArray(), .. comments, 1];
        using var ms = new MemoryStream();
        Page(id, 0, 2);
        Page(comment, 0, 0);
        Page(new byte[10], totalSamples, 4);
        return ms.ToArray();

        void Page(byte[] packet, long granule, byte flags)
        {
            var head = new byte[27];
            "OggS"u8.CopyTo(head);
            head[5] = flags;
            BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(6), granule);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(14), 0x1234);
            var lacing = new List<byte>();
            var left = packet.Length;
            while (left >= 255)
            {
                lacing.Add(255);
                left -= 255;
            }

            lacing.Add((byte)left);
            head[26] = (byte)lacing.Count;
            ms.Write(head);
            ms.Write(lacing.ToArray());
            ms.Write(packet);
        }
    }

    // ------------------------------------------------------------------ MP4

    public static byte[] Box(string type, params byte[][] children)
    {
        var body = children.SelectMany(c => c).ToArray();
        return [.. BigEndian(body.Length + 8), .. Encoding.Latin1.GetBytes(type), .. body];
    }

    public static byte[] FullBox(string type, byte version, params byte[][] children) => Box(type, [new byte[] { version, 0, 0, 0 }, .. children]);

    /// <summary>A movie header: creation time (seconds since 1904), timescale 1000, duration in ms.</summary>
    public static byte[] Mvhd(DateTime createdUtc, long durationMs)
    {
        var body = new byte[96];
        var seconds = (uint)(createdUtc - new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        BinaryPrimitives.WriteUInt32BigEndian(body, seconds);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), seconds);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8), 1000);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), (uint)durationMs);
        return FullBox("mvhd", 0, body);
    }

    /// <summary>A track header with a rotation matrix (0/90/180/270) and a coded size.</summary>
    public static byte[] Tkhd(int rotation, int width, int height)
    {
        var body = new byte[80];
        var (a, b, c, d) = rotation switch
        {
            90 => (0, 1, -1, 0),
            180 => (-1, 0, 0, -1),
            270 => (0, -1, 1, 0),
            _ => (1, 0, 0, 1),
        };
        var m = 36; // after times, ids, duration (20) and reserved/layer/group/volume (16)
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(m), a << 16);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(m + 4), b << 16);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(m + 12), c << 16);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(m + 16), d << 16);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(m + 32), 1 << 30);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(m + 36), (uint)width << 16);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(m + 40), (uint)height << 16);
        return FullBox("tkhd", 0, body);
    }

    public static byte[] Hdlr(string handler) => FullBox("hdlr", 0, [0, 0, 0, 0, .. Encoding.Latin1.GetBytes(handler), .. new byte[12], 0]);

    public static byte[] IlstText(string type, string value) => Box(type, Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(value)]));

    public static byte[] IlstData(string type, uint dataType, byte[] value) =>
        Box(type, Box("data", [.. BigEndian((int)dataType), 0, 0, 0, 0, .. value]));

    /// <summary>QuickTime metadata ('keys' + 'ilst' items referenced by index).</summary>
    public static byte[] QuickTimeMeta(params (string Key, string Value)[] items)
    {
        var keys = items.Select(i => Box("mdta", Encoding.UTF8.GetBytes(i.Key)).ToArray()).ToArray();
        var keysBox = Box("keys", [0, 0, 0, 0, .. BigEndian(items.Length), .. keys.SelectMany(k => k)]);
        var ilst = Box("ilst", items.Select((item, index) =>
            Box(Encoding.Latin1.GetString(BigEndian(index + 1)), Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(item.Value)]))).ToArray());
        return Box("meta", Hdlr("mdta"), keysBox, ilst);
    }

    public static byte[] Mp4(string brand, params byte[][] moovChildren) =>
        [.. Box("ftyp", [.. Encoding.Latin1.GetBytes(brand), 0, 0, 0, 0, .. Encoding.Latin1.GetBytes(brand), .. "isom"u8.ToArray()]), .. Box("moov", moovChildren)];

    // ------------------------------------------------------------------ RIFF INFO

    public static byte[] WithInfo(byte[] wav, params (string Id, string Value)[] items)
    {
        using var list = new MemoryStream();
        list.Write("INFO"u8);
        foreach (var (id, value) in items)
        {
            var bytes = Encoding.UTF8.GetBytes(value + "\0");
            list.Write(Encoding.ASCII.GetBytes(id));
            list.Write(BitConverter.GetBytes((uint)bytes.Length));
            list.Write(bytes);
            if (bytes.Length % 2 == 1)
            {
                list.WriteByte(0);
            }
        }

        var body = list.ToArray();
        byte[] chunk = [.. "LIST"u8.ToArray(), .. BitConverter.GetBytes((uint)body.Length), .. body];
        var result = wav.Concat(chunk).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)(result.Length - 8));
        return result;
    }

    // ------------------------------------------------------------------ GIF with a hostile frame (audit AUD-017)

    /// <summary>
    /// A two-frame GIF: a small logical screen and first frame, and a second frame whose image descriptor declares
    /// <paramref name="frameWidth"/>×<paramref name="frameHeight"/> pixels (with almost no data, so the file stays tiny).
    /// </summary>
    public static byte[] GifWithLargeSecondFrame(ushort screenWidth, ushort screenHeight, ushort frameWidth, ushort frameHeight)
    {
        using var ms = new MemoryStream();
        ms.Write("GIF89a"u8);
        ms.Write(BitConverter.GetBytes(screenWidth));
        ms.Write(BitConverter.GetBytes(screenHeight));
        ms.Write([0x80, 0, 0]); // global color table, 2 colors
        ms.Write([0, 0, 0, 255, 255, 255]);
        ms.Write([0x21, 0xFF, 0x0B, .. "NETSCAPE2.0"u8.ToArray(), 0x03, 0x01, 0, 0, 0]); // loop forever
        Frame(screenWidth, screenHeight);
        Frame(frameWidth, frameHeight);
        ms.WriteByte(0x3B);
        return ms.ToArray();

        void Frame(ushort w, ushort h)
        {
            ms.Write([0x21, 0xF9, 0x04, 0x00, 0x0A, 0x00, 0x00, 0x00]); // graphic control: 100 ms
            ms.WriteByte(0x2C);
            ms.Write([0, 0, 0, 0]);
            ms.Write(BitConverter.GetBytes(w));
            ms.Write(BitConverter.GetBytes(h));
            ms.WriteByte(0);
            ms.WriteByte(2); // LZW minimum code size
            ms.Write([0x02, 0x44, 0x01, 0x00]); // one tiny data sub-block (clear, pixel, end), then terminator
        }
    }
}
