using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// ISO base media / QuickTime (MP4, MOV, M4A, 3GP) box walking with seeks and hard bounds: only <c>moov</c> and the boxes that
/// hold facts are read (<c>mvhd</c>, <c>tkhd</c>, <c>hdlr</c>, <c>udta</c>, <c>meta</c>/<c>keys</c>/<c>ilst</c>); sample tables and
/// media data are skipped by offset. Recorded: duration, track rotation (matrix) and displayed size, which track kinds exist,
/// creation time (container UTC, or the QuickTime creation-date tag with its offset), iTunes tags (title, artist, album, genre,
/// track, year, cover presence), QuickTime make/model and the ISO 6709 location string.
/// </summary>
internal static class Mp4Metadata
{
    private const int MaxDepth = 8;
    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static void Read(BoundedReader file, MetadataBuilder b, Action<(long, int)>? cover = null)
    {
        var state = new State(b, cover);
        Walk(file, 0, file.Length, 0, state, parent: null);
        state.Finish();
    }

    private sealed class State(MetadataBuilder b, Action<(long, int)>? cover)
    {
        public MetadataBuilder B { get; } = b;

        public Action<(long, int)>? Cover { get; } = cover;

        public List<string> Keys { get; } = [];

        public string? Handler { get; set; }

        public (int Rotation, double Width, double Height)? PendingTrack { get; set; }

        public (int Rotation, double Width, double Height)? VideoTrack { get; set; }

        public DateTime? CreatedUtc { get; set; }

        public string? AppleCreationDate { get; set; }

        public string? Location { get; set; }

        public string? Make { get; set; }

        public string? Model { get; set; }

        public void Finish()
        {
            if (VideoTrack is { } v)
            {
                B.Rotation ??= v.Rotation;
                var (w, h) = v.Rotation is 90 or 270 ? (v.Height, v.Width) : (v.Width, v.Height);
                if (w >= 1 && h >= 1)
                {
                    B.Width ??= (int)Math.Round(w);
                    B.Height ??= (int)Math.Round(h);
                }
            }

            B.SetCamera(Make, Model);
            if (ParseAppleDate(AppleCreationDate) is { } local)
            {
                B.SetTaken(local.Local, local.Offset, TakenSource.ContainerLocal);
            }
            else if (CreatedUtc is { } utc)
            {
                B.SetTaken(utc, 0, TakenSource.ContainerUtc);
            }

            if (ParseIso6709(Location) is { } p)
            {
                B.SetLocation(p.Lat, p.Lon, p.Alt);
            }
        }
    }

    private static void Walk(BoundedReader file, long start, long end, int depth, State s, string? parent)
    {
        var at = start;
        while (at + 8 <= end && s.B.Visit())
        {
            var head = file.ReadAt(at, 8, s.B);
            if (head is null)
            {
                return;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = Encoding.Latin1.GetString(head, 4, 4);
            var headerSize = 8;
            if (size == 1)
            {
                var large = file.ReadAt(at + 8, 8, s.B);
                if (large is null)
                {
                    return;
                }

                size = BinaryPrimitives.ReadInt64BigEndian(large);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - at;
            }

            if (size < headerSize || at + size > end)
            {
                s.B.Note(at + size > end ? MediaIssues.TruncatedMetadata : MediaIssues.MalformedMetadata);
                return;
            }

            var bodyAt = at + headerSize;
            var bodySize = size - headerSize;
            Box(file, type, bodyAt, bodySize, depth, s, parent);
            at += size;
        }
    }

    private static void Box(BoundedReader file, string type, long at, long size, int depth, State s, string? parent)
    {
        if (depth >= MaxDepth)
        {
            s.B.Note(MediaIssues.MetadataLimitReached);
            return;
        }

        switch (type)
        {
            case "moov" or "udta" or "mdia" or "ilst":
                Walk(file, at, at + size, depth + 1, s, type);
                break;
            case "trak":
                s.Handler = null;
                s.PendingTrack = null;
                Walk(file, at, at + size, depth + 1, s, type);
                if (s.Handler == "vide" && s.PendingTrack is { } track && s.VideoTrack is null)
                {
                    s.VideoTrack = track;
                }

                break;
            case "meta":
                // ISO 'meta' is a full box (4 bytes version/flags); QuickTime 'meta' is not. Decide by where 'hdlr' is.
                var peek = file.ReadAt(at, Math.Min(size, 12), s.B);
                var full = peek is { Length: 12 } && Encoding.Latin1.GetString(peek, 8, 4) == "hdlr";
                Walk(file, at + (full ? 4 : 0), at + size, depth + 1, s, type);
                break;
            case "mvhd" when file.ReadAt(at, Math.Min(size, 32), s.B) is { Length: >= 20 } mvhd:
                var v1 = mvhd[0] == 1;
                var created = v1 && mvhd.Length >= 32 ? BinaryPrimitives.ReadUInt64BigEndian(mvhd.AsSpan(4)) : BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(4));
                var timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(v1 ? 20 : 12));
                var duration = v1 && mvhd.Length >= 32 ? BinaryPrimitives.ReadUInt64BigEndian(mvhd.AsSpan(24)) : BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(16));
                if (timescale > 0 && duration is > 0 and < ulong.MaxValue / 1000)
                {
                    s.B.Duration ??= TimeSpan.FromMilliseconds(duration * 1000.0 / timescale);
                }

                // 0 means "not set"; anything before 1970 or far in the future is not a real recording time.
                if (created > 0 && created < 200L * 365 * 86_400)
                {
                    var utc = Epoch1904.AddSeconds(created);
                    if (utc.Year is >= 1970 and <= 2100)
                    {
                        s.CreatedUtc ??= utc;
                    }
                }

                break;
            case "tkhd" when file.ReadAt(at, Math.Min(size, 104), s.B) is { Length: >= 84 } tkhd:
                var off = tkhd[0] == 1 ? 32 + 4 : 20 + 4; // past ids/times/duration
                off += 8 + 8; // reserved(8), layer/alt group/volume/reserved(8)
                if (off + 36 + 8 <= tkhd.Length)
                {
                    var a = BinaryPrimitives.ReadInt32BigEndian(tkhd.AsSpan(off)) / 65536.0;
                    var bb = BinaryPrimitives.ReadInt32BigEndian(tkhd.AsSpan(off + 4)) / 65536.0;
                    var rotation = (int)Math.Round(Math.Atan2(bb, a) * 180 / Math.PI);
                    rotation = ((rotation % 360) + 360) % 360;
                    var w = BinaryPrimitives.ReadUInt32BigEndian(tkhd.AsSpan(off + 36)) / 65536.0;
                    var h = BinaryPrimitives.ReadUInt32BigEndian(tkhd.AsSpan(off + 40)) / 65536.0;
                    s.PendingTrack = (rotation is 0 or 90 or 180 or 270 ? rotation : 0, w, h);
                }

                break;
            case "hdlr" when file.ReadAt(at, Math.Min(size, 12), s.B) is { Length: 12 } hdlr:
                var handler = Encoding.Latin1.GetString(hdlr, 8, 4);
                if (parent == "mdia")
                {
                    s.Handler = handler;
                    if (handler == "vide")
                    {
                        s.B.HasVideoTrack = true;
                    }
                    else if (handler == "soun")
                    {
                        s.B.HasAudioTrack = true;
                    }
                }

                break;
            case "keys" when file.ReadAt(at, size, s.B) is { Length: >= 8 } keys:
                var count = BinaryPrimitives.ReadUInt32BigEndian(keys.AsSpan(4));
                var p = 8;
                for (var i = 0u; i < count && p + 8 <= keys.Length && s.B.Visit(); i++)
                {
                    var entrySize = (int)BinaryPrimitives.ReadUInt32BigEndian(keys.AsSpan(p));
                    if (entrySize < 8 || p + entrySize > keys.Length)
                    {
                        s.B.Note(MediaIssues.MalformedMetadata);
                        break;
                    }

                    s.Keys.Add(Encoding.UTF8.GetString(keys, p + 8, entrySize - 8));
                    p += entrySize;
                }

                break;
            case "©xyz" when parent == "udta" && file.ReadAt(at, Math.Min(size, 256), s.B) is { Length: > 4 } xyz:
                s.Location ??= Encoding.UTF8.GetString(xyz, 4, Math.Min(BinaryPrimitives.ReadUInt16BigEndian(xyz), xyz.Length - 4));
                break;
            default:
                if (parent == "ilst")
                {
                    IlstItem(file, type, at, size, s);
                }

                break;
        }
    }

    /// <summary>One iTunes metadata item: a 'data' box holding a type indicator, a locale and the value.</summary>
    private static void IlstItem(BoundedReader file, string type, long at, long size, State s)
    {
        var head = file.ReadAt(at, Math.Min(size, 16), s.B);
        if (head is not { Length: 16 } || Encoding.Latin1.GetString(head, 4, 4) != "data")
        {
            return;
        }

        var dataSize = BinaryPrimitives.ReadUInt32BigEndian(head);
        var valueType = BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(8)) & 0x00FFFFFF;
        var valueAt = at + 16;
        var valueLength = Math.Min(dataSize, size) - 16;
        if (valueLength <= 0)
        {
            return;
        }

        // Items named by index refer to the 'keys' box (QuickTime metadata).
        var name = type;
        var index = (int)BinaryPrimitives.ReadUInt32BigEndian(Encoding.Latin1.GetBytes(type));
        if (index >= 1 && index <= s.Keys.Count)
        {
            name = s.Keys[index - 1];
        }

        if (type == "covr")
        {
            s.B.HasCover ??= true;
            if (valueType is 13 or 14 && valueLength <= int.MaxValue)
            {
                s.Cover?.Invoke((valueAt, (int)valueLength));
            }

            return;
        }

        if (type is "trkn" && file.ReadAt(valueAt, Math.Min(valueLength, 8), s.B) is { Length: >= 6 } trkn)
        {
            s.B.SetTrack(BinaryPrimitives.ReadUInt16BigEndian(trkn.AsSpan(2)), BinaryPrimitives.ReadUInt16BigEndian(trkn.AsSpan(4)));
            return;
        }

        if (type is "gnre" && file.ReadAt(valueAt, 2, s.B) is { } gnre)
        {
            var n = BinaryPrimitives.ReadUInt16BigEndian(gnre);
            s.B.SetGenre(AudioTags.Genre((n - 1).ToString(CultureInfo.InvariantCulture)));
            return;
        }

        if (valueType != 1 || valueLength > 64 * 1024 || file.ReadAt(valueAt, valueLength, s.B) is not { } bytes)
        {
            return;
        }

        var text = Encoding.UTF8.GetString(bytes);
        switch (name)
        {
            case "©nam":
                s.B.SetTitle(text);
                break;
            case "©ART" or "aART":
                s.B.SetArtist(text);
                break;
            case "©alb":
                s.B.SetAlbum(text);
                break;
            case "©gen":
                s.B.SetGenre(text);
                break;
            case "©day":
                s.B.SetYear(text);
                break;
            case "com.apple.quicktime.creationdate":
                s.AppleCreationDate ??= text;
                break;
            case "com.apple.quicktime.location.ISO6709":
                s.Location ??= text;
                break;
            case "com.apple.quicktime.make":
                s.Make ??= text;
                break;
            case "com.apple.quicktime.model":
                s.Model ??= text;
                break;
        }
    }

    /// <summary>"2024-05-01T10:20:30+0200" (also with "+02:00" or "Z").</summary>
    internal static (DateTime Local, int? Offset)? ParseAppleDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 19)
        {
            return null;
        }

        var s = value.Trim();
        if (s.Length == 24 && s[19] is '+' or '-' && s[22] != ':')
        {
            s = s[..22] + ":" + s[22..]; // +0200 → +02:00
        }

        return XmpReader.ParseIso(s);
    }

    /// <summary>ISO 6709 "+48.8577+002.2950+035.000/" (altitude optional).</summary>
    internal static (double Lat, double Lon, double? Alt)? ParseIso6709(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var numbers = new List<double>(3);
        var s = value.Trim().TrimEnd('/');
        var i = 0;
        while (i < s.Length && numbers.Count < 3)
        {
            if (s[i] is not ('+' or '-'))
            {
                return null;
            }

            var j = i + 1;
            while (j < s.Length && (char.IsAsciiDigit(s[j]) || s[j] == '.'))
            {
                j++;
            }

            if (!double.TryParse(s.AsSpan(i, j - i), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n))
            {
                return null;
            }

            numbers.Add(n);
            i = j;
            if (i < s.Length && s[i] is not ('+' or '-'))
            {
                break; // e.g. "CRSWGS_84"
            }
        }

        return numbers.Count >= 2 ? (numbers[0], numbers[1], numbers.Count > 2 ? numbers[2] : null) : null;
    }
}
