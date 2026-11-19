using System.Buffers.Binary;
using System.Text;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// Embedded audio tags read by structure walking with hard bounds: ID3v2.2/2.3/2.4 (MP3, also inside WAV), ID3v1 (fallback),
/// FLAC metadata blocks (STREAMINFO, VORBIS_COMMENT, PICTURE), Ogg Vorbis/Opus headers and comments (plus the duration from the
/// last page), and RIFF INFO lists (WAV, AVI). Recorded: title, artist, album, genre, track/total, year, cover presence; FLAC/Ogg
/// sample rate, channels and duration when the stream header states them. Picture bytes are only located, never decoded here.
/// </summary>
internal static class AudioTags
{
    private const int MaxTextFrame = 64 * 1024;

    public static void Read(BoundedReader file, ContentFormat format, MetadataBuilder b)
    {
        switch (format)
        {
            case ContentFormat.Mp3:
                Id3v2(file, 0, b);
                Id3v1(file, b);
                break;
            case ContentFormat.Flac:
                Flac(file, b, picture: null);
                break;
            case ContentFormat.Ogg:
                Ogg(file, b);
                break;
            case ContentFormat.Wav or ContentFormat.Avi:
                Riff(file, b);
                break;
            case ContentFormat.Matroska:
                MatroskaTags.Read(file, b); // Phase 13.2 (MKV, WebM)
                break;
            case ContentFormat.Asf:
                AsfTags.Read(file, b); // Phase 13.2 (WMV, WMA)
                break;
        }
    }

    /// <summary>Where an embedded cover picture lies (offset, length) in an MP3 (APIC) or FLAC (PICTURE) file; null when none.</summary>
    public static (long Offset, int Length)? FindCover(BoundedReader file, ContentFormat format)
    {
        var b = new MetadataBuilder();
        (long, int)? found = null;
        if (format == ContentFormat.Mp3)
        {
            Id3v2(file, 0, b, picture: p => found ??= p);
        }
        else if (format == ContentFormat.Flac)
        {
            Flac(file, b, picture: p => found ??= p);
        }

        return found;
    }

    // ------------------------------------------------------------------ ID3v2

    internal static void Id3v2(BoundedReader file, long start, MetadataBuilder b, Action<(long, int)>? picture = null)
    {
        var header = file.ReadAt(start, 10);
        if (header is null || !header.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            return;
        }

        var version = header[3];
        var flags = header[5];
        if (version is < 2 or > 4 || !IsSynchsafe(header.AsSpan(6, 4)))
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        var tagSize = Synchsafe(header.AsSpan(6, 4));
        var end = start + 10 + tagSize;
        if (end > file.Length)
        {
            b.Note(MediaIssues.TruncatedMetadata);
            end = file.Length;
        }

        if ((flags & 0x80) != 0)
        {
            // Whole-tag unsynchronisation (rare): undo it in memory, within the block limit.
            var whole = file.ReadAt(start + 10, end - start - 10, b);
            if (whole is null)
            {
                return;
            }

            Frames(Unsync(whole), version, b, baseOffset: null, picture: null);
            return;
        }

        long at = start + 10;
        if ((flags & 0x40) != 0 && version >= 3)
        {
            var ext = file.ReadAt(at, 4, b);
            if (ext is null)
            {
                return;
            }

            var extSize = version == 4 ? Synchsafe(ext) : BinaryPrimitives.ReadUInt32BigEndian(ext) + 4;
            at += extSize;
        }

        var headerSize = version == 2 ? 6 : 10;
        while (at + headerSize <= end && b.Visit())
        {
            var fh = file.ReadAt(at, headerSize, b);
            if (fh is null || fh[0] == 0)
            {
                break; // padding
            }

            var id = Encoding.ASCII.GetString(fh, 0, version == 2 ? 3 : 4);
            long size = version switch
            {
                2 => (fh[3] << 16) | (fh[4] << 8) | fh[5],
                3 => BinaryPrimitives.ReadUInt32BigEndian(fh.AsSpan(4)),
                _ => IsSynchsafe(fh.AsSpan(4, 4)) ? Synchsafe(fh.AsSpan(4, 4)) : BinaryPrimitives.ReadUInt32BigEndian(fh.AsSpan(4)),
            };
            var frameFlags = version == 2 ? 0 : (fh[8] << 8) | fh[9];
            var dataAt = at + headerSize;
            if (size <= 0 || dataAt + size > end || !id.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            // Compressed or encrypted frames are skipped (v2.3: 0x0080/0x0040; v2.4: 0x0008/0x0004).
            var unreadable = version == 3 ? (frameFlags & 0x00C0) != 0 : version == 4 && (frameFlags & 0x000C) != 0;
            var frameUnsync = version == 4 && (frameFlags & 0x0002) != 0;
            if (!unreadable)
            {
                if (id is "APIC" or "PIC")
                {
                    b.HasCover ??= true;
                    if (picture is not null && !frameUnsync && size <= int.MaxValue)
                    {
                        PictureFrame(file, dataAt, (int)size, version, picture);
                    }
                }
                else if (id.StartsWith('T') && size <= MaxTextFrame && file.ReadAt(dataAt, size, b) is { } data)
                {
                    TextFrame(id, frameUnsync ? Unsync(data) : data, b);
                }
            }

            at = dataAt + size;
        }
    }

    private static void Frames(byte[] tag, byte version, MetadataBuilder b, long? baseOffset, Action<(long, int)>? picture)
    {
        var headerSize = version == 2 ? 6 : 10;
        var at = 0;
        while (at + headerSize <= tag.Length && tag[at] != 0 && b.Visit())
        {
            var id = Encoding.ASCII.GetString(tag, at, version == 2 ? 3 : 4);
            int size = version == 2 ? (tag[at + 3] << 16) | (tag[at + 4] << 8) | tag[at + 5]
                : version == 4 ? (int)Synchsafe(tag.AsSpan(at + 4, 4)) : (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(tag.AsSpan(at + 4)), int.MaxValue);
            if (size <= 0 || at + headerSize + size > tag.Length)
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            if (id is "APIC" or "PIC")
            {
                b.HasCover ??= true;
            }
            else if (id.StartsWith('T') && size <= MaxTextFrame)
            {
                TextFrame(id, tag.AsSpan(at + headerSize, size).ToArray(), b);
            }

            at += headerSize + size;
        }
    }

    private static void TextFrame(string id, byte[] data, MetadataBuilder b)
    {
        if (data.Length < 2)
        {
            return;
        }

        var text = DecodeText(data[0], data.AsSpan(1));
        // v2.4 separates multiple values with NUL; the first is kept.
        var first = text.Split('\0', 2)[0];
        switch (id)
        {
            case "TIT2" or "TT2":
                b.SetTitle(first);
                break;
            case "TPE1" or "TP1":
                b.SetArtist(first);
                break;
            case "TALB" or "TAL":
                b.SetAlbum(first);
                break;
            case "TCON" or "TCO":
                b.SetGenre(Genre(first));
                break;
            case "TRCK" or "TRK":
                b.SetTrack(first);
                break;
            case "TYER" or "TYE" or "TDRC" or "TORY" or "TDOR":
                b.SetYear(first);
                break;
        }
    }

    private static void PictureFrame(BoundedReader file, long dataAt, int size, byte version, Action<(long, int)> picture)
    {
        // APIC: encoding, MIME\0, picture type, description\0 (encoded), data. PIC (v2.2): encoding, format(3), type, description\0, data.
        var head = file.ReadUpTo(dataAt, Math.Min(size, 1024));
        if (head.Length < 4)
        {
            return;
        }

        var encoding = head[0];
        var at = 1;
        if (version == 2)
        {
            at += 3;
        }
        else
        {
            var mimeEnd = Array.IndexOf(head, (byte)0, at);
            if (mimeEnd < 0)
            {
                return;
            }

            at = mimeEnd + 1;
        }

        at++; // picture type
        var wide = encoding is 1 or 2;
        while (at < head.Length)
        {
            if (wide ? at + 1 < head.Length && head[at] == 0 && head[at + 1] == 0 : head[at] == 0)
            {
                at += wide ? 2 : 1;
                if (at < size)
                {
                    picture((dataAt + at, size - at));
                }

                return;
            }

            at += wide ? 2 : 1;
        }
    }

    private static string DecodeText(byte encoding, ReadOnlySpan<byte> data) => encoding switch
    {
        0 => Encoding.Latin1.GetString(data),
        1 => data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF ? Encoding.BigEndianUnicode.GetString(data[2..])
            : Encoding.Unicode.GetString(data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE ? data[2..] : data),
        2 => Encoding.BigEndianUnicode.GetString(data),
        _ => Encoding.UTF8.GetString(data),
    };

    /// <summary>"(13)", "(13)Pop", "13" or "Pop" → the name (ID3v1 numbers map to the standard list).</summary>
    internal static string? Genre(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var s = value.Trim();
        if (s.StartsWith('(') && s.IndexOf(')') is var close and > 1)
        {
            var rest = s[(close + 1)..].Trim();
            if (rest.Length > 0)
            {
                return rest;
            }

            s = s[1..close];
        }

        return int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? n < Id3v1Genres.Length ? Id3v1Genres[n] : null
            : s;
    }

    private static bool IsSynchsafe(ReadOnlySpan<byte> b) => (b[0] | b[1] | b[2] | b[3]) < 0x80;

    private static long Synchsafe(ReadOnlySpan<byte> b) => (b[0] << 21) | (b[1] << 14) | (b[2] << 7) | b[3];

    private static byte[] Unsync(byte[] data)
    {
        var result = new List<byte>(data.Length);
        for (var i = 0; i < data.Length; i++)
        {
            result.Add(data[i]);
            if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0)
            {
                i++;
            }
        }

        return [.. result];
    }

    private static void Id3v1(BoundedReader file, MetadataBuilder b)
    {
        if (file.Length < 128 || file.ReadAt(file.Length - 128, 128) is not { } tag || !tag.AsSpan(0, 3).SequenceEqual("TAG"u8))
        {
            return;
        }

        b.SetTitle(MetadataBuilder.Latin1(tag.AsSpan(3, 30)));
        b.SetArtist(MetadataBuilder.Latin1(tag.AsSpan(33, 30)));
        b.SetAlbum(MetadataBuilder.Latin1(tag.AsSpan(63, 30)));
        b.SetYear(MetadataBuilder.Latin1(tag.AsSpan(93, 4)));
        if (tag[125] == 0 && tag[126] != 0)
        {
            b.SetTrack(tag[126], 0); // ID3v1.1
        }

        if (tag[127] < Id3v1Genres.Length)
        {
            b.SetGenre(Id3v1Genres[tag[127]]);
        }
    }

    // ------------------------------------------------------------------ FLAC

    private static void Flac(BoundedReader file, MetadataBuilder b, Action<(long, int)>? picture)
    {
        long at = 4; // "fLaC"
        if (file.ReadAt(0, 4) is not { } magic || !magic.AsSpan().SequenceEqual("fLaC"u8))
        {
            return; // an ID3 tag before the FLAC stream is not supported (the detector does not call such a file FLAC)
        }

        while (at + 4 <= file.Length && b.Visit())
        {
            var head = file.ReadAt(at, 4, b);
            if (head is null)
            {
                break;
            }

            var last = (head[0] & 0x80) != 0;
            var type = head[0] & 0x7F;
            var length = (head[1] << 16) | (head[2] << 8) | head[3];
            var dataAt = at + 4;
            if (dataAt + length > file.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            switch (type)
            {
                case 0 when length >= 18 && file.ReadAt(dataAt, 18, b) is { } info:
                    var rate = (info[10] << 12) | (info[11] << 4) | (info[12] >> 4);
                    var channels = ((info[12] >> 1) & 0x07) + 1;
                    var bits = (((info[12] & 1) << 4) | (info[13] >> 4)) + 1;
                    var samples = ((long)(info[13] & 0x0F) << 32) | BinaryPrimitives.ReadUInt32BigEndian(info.AsSpan(14));
                    if (rate > 0)
                    {
                        b.SampleRate ??= rate;
                        b.Channels ??= channels;
                        b.BitDepth ??= bits;
                        if (samples > 0)
                        {
                            b.Duration ??= TimeSpan.FromMilliseconds(samples * 1000.0 / rate);
                        }
                    }

                    b.AudioCodec ??= "FLAC";
                    break;
                case 4 when file.ReadAt(dataAt, length, b) is { } comments:
                    VorbisComments(comments, b);
                    break;
                case 6:
                    b.HasCover ??= true;
                    if (picture is not null && file.ReadAt(dataAt, Math.Min(length, 8 + 1024 * 2), null) is { } pic)
                    {
                        // type(4) mimeLen(4) mime descLen(4) desc width height depth colors dataLen(4) data
                        var p = 4;
                        var mime = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(pic.AsSpan(p)), 1024);
                        p += 4 + mime;
                        if (p + 4 <= pic.Length)
                        {
                            var desc = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(pic.AsSpan(p)), 1024);
                            p += 4 + desc + 16;
                            if (p + 4 <= pic.Length)
                            {
                                var dataLength = BinaryPrimitives.ReadUInt32BigEndian(pic.AsSpan(p));
                                p += 4;
                                if (p + (long)dataLength <= length)
                                {
                                    picture((dataAt + p, (int)dataLength));
                                }
                            }
                        }
                    }

                    break;
            }

            at = dataAt + length;
            if (last)
            {
                break;
            }
        }
    }

    /// <summary>Vorbis comment block: vendor string, count, then "KEY=value" UTF-8 entries.</summary>
    internal static void VorbisComments(ReadOnlySpan<byte> data, MetadataBuilder b)
    {
        if (data.Length < 8)
        {
            b.Note(MediaIssues.TruncatedMetadata);
            return;
        }

        var vendor = BinaryPrimitives.ReadUInt32LittleEndian(data);
        long at = 4 + (long)vendor;
        if (at + 4 > data.Length)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)at..]);
        at += 4;
        string? total = null;
        for (var i = 0u; i < count && b.Visit(); i++)
        {
            if (at + 4 > data.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[(int)at..]);
            at += 4;
            if (at + length > data.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            var entry = data.Slice((int)at, (int)length);
            at += length;
            var eq = entry.IndexOf((byte)'=');
            if (eq <= 0)
            {
                continue;
            }

            var key = Encoding.ASCII.GetString(entry[..eq]).ToUpperInvariant();
            if (key == "METADATA_BLOCK_PICTURE")
            {
                b.HasCover ??= true;
                continue;
            }

            if (entry.Length - eq - 1 > MaxTextFrame)
            {
                continue;
            }

            var value = Encoding.UTF8.GetString(entry[(eq + 1)..]);
            switch (key)
            {
                case "TITLE":
                    b.SetTitle(value);
                    break;
                case "ARTIST":
                    b.SetArtist(value);
                    break;
                case "ALBUM":
                    b.SetAlbum(value);
                    break;
                case "GENRE":
                    b.SetGenre(value);
                    break;
                case "TRACKNUMBER":
                    b.SetTrack(value);
                    break;
                case "TRACKTOTAL" or "TOTALTRACKS":
                    total ??= value;
                    break;
                case "DATE" or "YEAR":
                    b.SetYear(value);
                    break;
            }
        }

        b.SetTrackCount(total);
    }

    // ------------------------------------------------------------------ Ogg

    private static void Ogg(BoundedReader file, MetadataBuilder b)
    {
        // Collect the first three packets of the first logical stream (identification, comments, setup) from the first pages.
        var packets = new List<byte[]>();
        var current = new List<byte>();
        long at = 0;
        uint serial = 0;
        var pages = 0;
        while (packets.Count < 2 && at + 27 <= file.Length && pages++ < 64 && b.Visit())
        {
            var head = file.ReadAt(at, 27, b);
            if (head is null || !head.AsSpan(0, 4).SequenceEqual("OggS"u8))
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(14));
            if (pages == 1)
            {
                serial = pageSerial;
            }

            var segments = head[26];
            var table = file.ReadAt(at + 27, segments, b);
            if (table is null)
            {
                break;
            }

            var dataAt = at + 27 + segments;
            var pageLength = table.Sum(s => (long)s);
            if (pageSerial != serial)
            {
                at = dataAt + pageLength;
                continue;
            }

            var data = file.ReadAt(dataAt, pageLength, b);
            if (data is null)
            {
                break;
            }

            var offset = 0;
            foreach (var lacing in table)
            {
                current.AddRange(data.AsSpan(offset, lacing).ToArray());
                offset += lacing;
                if (current.Count > MediaLimits.MaxMetadataBlockBytes)
                {
                    b.Note(MediaIssues.MetadataLimitReached);
                    return;
                }

                if (lacing < 255)
                {
                    packets.Add([.. current]);
                    current.Clear();
                    if (packets.Count == 2)
                    {
                        break;
                    }
                }
            }

            at = dataAt + pageLength;
        }

        if (packets.Count == 0)
        {
            return;
        }

        var id = packets[0];
        int rate = 0;
        long preSkip = 0;
        var opus = false;
        if (id.Length >= 30 && id[0] == 1 && id.AsSpan(1, 6).SequenceEqual("vorbis"u8))
        {
            b.Channels ??= id[11];
            rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(id.AsSpan(12));
            b.SampleRate ??= rate > 0 ? rate : null;
            b.AudioCodec ??= "Vorbis";
        }
        else if (id.Length >= 19 && id.AsSpan(0, 8).SequenceEqual("OpusHead"u8))
        {
            opus = true;
            b.Channels ??= id[9];
            preSkip = BinaryPrimitives.ReadUInt16LittleEndian(id.AsSpan(10));
            var input = (int)BinaryPrimitives.ReadUInt32LittleEndian(id.AsSpan(12));
            b.SampleRate ??= input > 0 ? input : null;
            rate = 48_000; // Opus granule positions always count 48 kHz samples
            b.AudioCodec ??= "Opus";
        }

        if (packets.Count > 1)
        {
            var c = packets[1];
            if (c.Length > 7 && c[0] == 3 && c.AsSpan(1, 6).SequenceEqual("vorbis"u8))
            {
                VorbisComments(c.AsSpan(7), b);
            }
            else if (c.Length > 8 && c.AsSpan(0, 8).SequenceEqual("OpusTags"u8))
            {
                VorbisComments(c.AsSpan(8), b);
            }
        }

        // Duration: granule position of the last page of this stream (searched in the last 64 KiB).
        if (rate > 0 && b.Duration is null)
        {
            var tailStart = Math.Max(0, file.Length - 65_536);
            var tail = file.ReadUpTo(tailStart, 65_536);
            for (var i = tail.Length - 27; i >= 0; i--)
            {
                if (tail[i] == 'O' && tail.AsSpan(i, 4).SequenceEqual("OggS"u8) && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 14)) == serial)
                {
                    var granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6));
                    var samples = opus ? granule - preSkip : granule;
                    if (samples > 0)
                    {
                        b.Duration = TimeSpan.FromMilliseconds(samples * 1000.0 / rate);
                    }

                    break;
                }
            }
        }
    }

    // ------------------------------------------------------------------ RIFF (WAV, AVI)

    private static void Riff(BoundedReader file, MetadataBuilder b)
    {
        long at = 12;
        var end = file.Length;
        while (at + 8 <= end && b.Visit())
        {
            var head = file.ReadAt(at, 8, b);
            if (head is null)
            {
                break;
            }

            var id = Encoding.ASCII.GetString(head, 0, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
            var dataAt = at + 8;
            if (dataAt + size > end)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            if (id == "LIST" && size >= 4 && file.ReadAt(dataAt, 4) is { } kind && kind.AsSpan().SequenceEqual("INFO"u8)
                && file.ReadAt(dataAt + 4, size - 4, b) is { } info)
            {
                Info(info, b);
            }
            else if (id is "id3 " or "ID3 ")
            {
                Id3v2(file, dataAt, b);
            }

            at = dataAt + size + (size & 1);
        }
    }

    private static void Info(ReadOnlySpan<byte> list, MetadataBuilder b)
    {
        var at = 0;
        while (at + 8 <= list.Length && b.Visit())
        {
            var id = Encoding.ASCII.GetString(list.Slice(at, 4));
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(list[(at + 4)..]), int.MaxValue);
            if (at + 8 + (long)size > list.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            var value = MetadataBuilder.Utf8(list.Slice(at + 8, size));
            switch (id)
            {
                case "INAM":
                    b.SetTitle(value);
                    break;
                case "IART":
                    b.SetArtist(value);
                    break;
                case "IPRD":
                    b.SetAlbum(value);
                    break;
                case "IGNR":
                    b.SetGenre(value);
                    break;
                case "ITRK" or "IPRT":
                    b.SetTrack(value);
                    break;
                case "ICRD":
                    b.SetYear(value);
                    break;
            }

            at += 8 + size + (size & 1);
        }
    }

    /// <summary>The 80 genres of the ID3v1 specification (numbers 0–79).</summary>
    private static readonly string[] Id3v1Genres =
    [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop", "Jazz", "Metal", "New Age", "Oldies",
        "Other", "Pop", "R&B", "Rap", "Reggae", "Rock", "Techno", "Industrial", "Alternative", "Ska", "Death Metal", "Pranks",
        "Soundtrack", "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk", "Fusion", "Trance", "Classical", "Instrumental",
        "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise", "AlternRock", "Bass", "Soul", "Punk", "Space", "Meditative",
        "Instrumental Pop", "Instrumental Rock", "Ethnic", "Gothic", "Darkwave", "Techno-Industrial", "Electronic", "Pop-Folk",
        "Eurodance", "Dream", "Southern Rock", "Comedy", "Cult", "Gangsta", "Top 40", "Christian Rap", "Pop/Funk", "Jungle",
        "Native American", "Cabaret", "New Wave", "Psychadelic", "Rave", "Showtunes", "Trailer", "Lo-Fi", "Tribal", "Acid Punk",
        "Acid Jazz", "Polka", "Retro", "Musical", "Rock & Roll", "Hard Rock",
    ];
}
