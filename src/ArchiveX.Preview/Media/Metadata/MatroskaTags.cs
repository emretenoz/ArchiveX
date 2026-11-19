using System.Buffers.Binary;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// Matroska / WebM (Phase 13.2): EBML element walking with seeks and hard bounds. Read: segment <c>Info</c> (duration, title, UTC
/// date), <c>Tracks</c> (track kinds, codec ids, pixel size, sampling rate, channels) and <c>Tags</c> (TITLE, ARTIST, ALBUM via the
/// album-level TITLE, GENRE, DATE_RELEASED/DATE_RECORDED, PART_NUMBER/TOTAL_PARTS). Clusters (the media data) are skipped by size;
/// <c>Tags</c> written after the clusters are found through the <c>SeekHead</c>. Every element size is checked against its parent.
/// </summary>
internal static class MatroskaTags
{
    private const uint Ebml = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint SeekHead = 0x114D9B74;
    private const uint Seek = 0x4DBB;
    private const uint SeekId = 0x53AB;
    private const uint SeekPosition = 0x53AC;
    private const uint Info = 0x1549A966;
    private const uint TimecodeScale = 0x2AD7B1;
    private const uint DurationId = 0x4489;
    private const uint TitleId = 0x7BA9;
    private const uint DateUtc = 0x4461;
    private const uint Tracks = 0x1654AE6B;
    private const uint TrackEntry = 0xAE;
    private const uint TrackType = 0x83;
    private const uint CodecId = 0x86;
    private const uint VideoId = 0xE0;
    private const uint PixelWidth = 0xB0;
    private const uint PixelHeight = 0xBA;
    private const uint AudioId = 0xE1;
    private const uint SamplingFrequency = 0xB5;
    private const uint ChannelsId = 0x9F;
    private const uint Tags = 0x1254C367;
    private const uint Tag = 0x7373;
    private const uint Targets = 0x63C0;
    private const uint TargetTypeValue = 0x68CA;
    private const uint SimpleTag = 0x67C8;
    private const uint TagName = 0x45A3;
    private const uint TagString = 0x4487;
    private const uint Cluster = 0x1F43B675;

    /// <summary>Largest master element (Info, Tracks, Tags, SeekHead) read in one piece.</summary>
    private const int MaxMasterBytes = 1024 * 1024;

    private static readonly DateTime Epoch2001 = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static void Read(BoundedReader file, MetadataBuilder b)
    {
        if (Element(file, 0, file.Length, b) is not { Id: Ebml } header)
        {
            return;
        }

        if (Element(file, header.End, file.Length, b) is not { Id: Segment } segment)
        {
            return;
        }

        var wanted = new HashSet<uint> { Info, Tracks, Tags };
        var seen = new HashSet<long>();
        var targets = new List<long>();
        long at = segment.DataAt;
        while (at < segment.End && b.Visit())
        {
            if (Element(file, at, segment.End, b) is not { } e)
            {
                break;
            }

            if (e.Id == Cluster || e.UnknownSize)
            {
                break; // media data: what follows is reached through the SeekHead
            }

            if (e.Id == SeekHead && Master(file, e, b) is { } seekHead)
            {
                targets.AddRange(SeekTargets(seekHead, segment.DataAt, wanted));
            }
            else if (wanted.Contains(e.Id) && seen.Add(e.Start))
            {
                Apply(file, e, b);
            }

            at = e.End;
        }

        foreach (var target in targets.Distinct().Where(t => t >= segment.DataAt && t < segment.End && !seen.Contains(t)).Take(8))
        {
            if (Element(file, target, segment.End, b) is { } e && wanted.Contains(e.Id) && seen.Add(e.Start))
            {
                Apply(file, e, b);
            }
        }
    }

    private readonly record struct El(uint Id, long Start, long DataAt, long End, bool UnknownSize);

    private static void Apply(BoundedReader file, El e, MetadataBuilder b)
    {
        if (Master(file, e, b) is not { } data)
        {
            return;
        }

        switch (e.Id)
        {
            case Info:
                ReadInfo(data, b);
                break;
            case Tracks:
                ReadTracks(data, b);
                break;
            case Tags:
                ReadTags(data, b);
                break;
        }
    }

    private static void ReadInfo(ReadOnlySpan<byte> data, MetadataBuilder b)
    {
        ulong scale = 1_000_000; // ns per tick
        double? duration = null;
        foreach (var (id, value) in Children(data, b))
        {
            switch (id)
            {
                case TimecodeScale when Unsigned(value) is { } s and > 0 and < 1_000_000_000_000:
                    scale = s;
                    break;
                case DurationId:
                    duration = Float(value);
                    break;
                case TitleId:
                    b.SetTitle(MetadataBuilder.Utf8(value));
                    break;
                case DateUtc when value.Length == 8:
                    var ns = BinaryPrimitives.ReadInt64BigEndian(value);
                    if (ns is > -3_000_000_000_000_000_000 and < 3_000_000_000_000_000_000)
                    {
                        b.SetTaken(Epoch2001.AddTicks(ns / 100), 0, TakenSource.ContainerUtc);
                    }

                    break;
            }
        }

        if (duration is { } ticks && double.IsFinite(ticks) && ticks > 0)
        {
            var seconds = ticks * scale / 1e9;
            if (seconds is > 0 and < 10 * 365 * 24 * 3600.0)
            {
                b.Duration ??= TimeSpan.FromSeconds(seconds);
            }
        }
    }

    private static void ReadTracks(ReadOnlySpan<byte> data, MetadataBuilder b)
    {
        foreach (var (id, entry) in Children(data, b))
        {
            if (id != TrackEntry)
            {
                continue;
            }

            ulong? type = null;
            string? codec = null;
            int? width = null, height = null, channels = null, rate = null;
            foreach (var (field, value) in Children(entry, b))
            {
                switch (field)
                {
                    case TrackType:
                        type = Unsigned(value);
                        break;
                    case CodecId:
                        codec = MetadataBuilder.Latin1(value);
                        break;
                    case VideoId:
                        foreach (var (v, x) in Children(value, b))
                        {
                            if (v == PixelWidth && Unsigned(x) is { } w and > 0 and < 1_000_000)
                            {
                                width = (int)w;
                            }
                            else if (v == PixelHeight && Unsigned(x) is { } h and > 0 and < 1_000_000)
                            {
                                height = (int)h;
                            }
                        }

                        break;
                    case AudioId:
                        foreach (var (a, x) in Children(value, b))
                        {
                            if (a == SamplingFrequency && Float(x) is { } f && double.IsFinite(f) && f is >= 1 and < 10_000_000)
                            {
                                rate = (int)Math.Round(f);
                            }
                            else if (a == ChannelsId && Unsigned(x) is { } c and > 0 and < 1024)
                            {
                                channels = (int)c;
                            }
                        }

                        break;
                }
            }

            if (type == 1 && b.HasVideoTrack != true)
            {
                b.HasVideoTrack = true;
                b.VideoCodec ??= MediaLimits.CleanText(codec);
                b.Width ??= width;
                b.Height ??= height;
            }
            else if (type == 2 && b.HasAudioTrack != true)
            {
                b.HasAudioTrack = true;
                b.AudioCodec ??= MediaLimits.CleanText(codec);
                b.SampleRate ??= rate;
                b.Channels ??= channels;
            }
        }
    }

    private static void ReadTags(ReadOnlySpan<byte> data, MetadataBuilder b)
    {
        foreach (var (id, tag) in Children(data, b))
        {
            if (id != Tag)
            {
                continue;
            }

            ulong level = 50; // TargetTypeValue default: album / movie / episode
            var simple = new List<(string Name, string Value)>();
            foreach (var (field, value) in Children(tag, b))
            {
                if (field == Targets)
                {
                    foreach (var (t, x) in Children(value, b))
                    {
                        if (t == TargetTypeValue && Unsigned(x) is { } v)
                        {
                            level = v;
                        }
                    }
                }
                else if (field == SimpleTag)
                {
                    string? name = null, text = null;
                    foreach (var (s, x) in Children(value, b))
                    {
                        if (s == TagName)
                        {
                            name = MetadataBuilder.Utf8(x).Trim().ToUpperInvariant();
                        }
                        else if (s == TagString)
                        {
                            text = MetadataBuilder.Utf8(x);
                        }
                    }

                    if (name is not null && text is not null)
                    {
                        simple.Add((name, text));
                    }
                }
            }

            foreach (var (name, value) in simple)
            {
                Set(b, name, value, level);
            }
        }
    }

    /// <summary>Tag names from the Matroska tagging specification. TITLE at an album/collection level (≥ 50) of an audio file is the album.</summary>
    private static void Set(MetadataBuilder b, string name, string value, ulong level)
    {
        switch (name)
        {
            case "TITLE" when level >= 50 && b.HasVideoTrack != true && b.HasAudioTrack == true:
                b.SetAlbum(value);
                break;
            case "TITLE":
                b.SetTitle(value);
                break;
            case "ARTIST" or "LEAD_PERFORMER":
                b.SetArtist(value);
                break;
            case "ALBUM":
                b.SetAlbum(value);
                break;
            case "GENRE":
                b.SetGenre(value);
                break;
            case "DATE_RELEASED" or "DATE_RECORDED":
                b.SetYear(value);
                break;
            case "PART_NUMBER" when level < 50:
                b.SetTrack(value);
                break;
            case "TOTAL_PARTS" when level >= 50:
                b.SetTrackCount(value);
                break;
        }
    }

    private static List<long> SeekTargets(byte[] seekHead, long segmentData, HashSet<uint> wanted)
    {
        var result = new List<long>();
        var b = new MetadataBuilder(); // budget for this list only; issues of the real walk are not affected
        foreach (var (id, seek) in Children(seekHead, b))
        {
            if (id != Seek)
            {
                continue;
            }

            uint? target = null;
            ulong? position = null;
            foreach (var (f, value) in Children(seek, b))
            {
                if (f == SeekId && value.Length is > 0 and <= 4)
                {
                    uint v = 0;
                    foreach (var x in value)
                    {
                        v = (v << 8) | x;
                    }

                    target = v;
                }
                else if (f == SeekPosition)
                {
                    position = Unsigned(value);
                }
            }

            if (target is { } t && wanted.Contains(t) && position is { } p && p < long.MaxValue / 2)
            {
                result.Add(segmentData + (long)p);
            }
        }

        return result;
    }

    private static byte[]? Master(BoundedReader file, El e, MetadataBuilder b)
    {
        if (e.End - e.DataAt > MaxMasterBytes)
        {
            b.Note(MediaIssues.MetadataLimitReached);
            return null;
        }

        return file.ReadAt(e.DataAt, e.End - e.DataAt, b);
    }

    /// <summary>The element header at <paramref name="at"/>: ID (1–4 bytes, marker kept), size (1–8 bytes vint), checked against <paramref name="limit"/>.</summary>
    private static El? Element(BoundedReader file, long at, long limit, MetadataBuilder b)
    {
        var head = file.ReadUpTo(at, 12);
        if (head.Length < 2 || !Id(head, out var id, out var idLength) || !Size(head.AsSpan(idLength), out var size, out var sizeLength, out var unknown))
        {
            if (head.Length > 0)
            {
                b.Note(MediaIssues.MalformedMetadata);
            }

            return null;
        }

        var dataAt = at + idLength + sizeLength;
        var end = unknown ? limit : dataAt + (long)Math.Min(size, (ulong)long.MaxValue / 2);
        if (end > limit || dataAt > limit)
        {
            b.Note(MediaIssues.TruncatedMetadata);
            return null;
        }

        return new El(id, at, dataAt, end, unknown);
    }

    /// <summary>Children of a master element held in memory (the same checks, nothing read past the parent).</summary>
    private static List<(uint Id, byte[] Value)> Children(ReadOnlySpan<byte> data, MetadataBuilder b)
    {
        var result = new List<(uint, byte[])>();
        while (data.Length >= 2 && b.Visit())
        {
            if (!Id(data, out var id, out var idLength) || !Size(data[idLength..], out var size, out var sizeLength, out var unknown) || unknown
                || size > (ulong)(data.Length - idLength - sizeLength))
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var start = idLength + sizeLength;
            result.Add((id, data.Slice(start, (int)size).ToArray()));
            data = data[(start + (int)size)..];
        }

        return result;
    }

    private static bool Id(ReadOnlySpan<byte> data, out uint id, out int length)
    {
        id = 0;
        length = data.Length == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 24 + 1;
        if (length is < 1 or > 4 || data.Length < length)
        {
            return false;
        }

        for (var i = 0; i < length; i++)
        {
            id = (id << 8) | data[i];
        }

        return true;
    }

    private static bool Size(ReadOnlySpan<byte> data, out ulong size, out int length, out bool unknown)
    {
        size = 0;
        unknown = false;
        length = data.Length == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)data[0]) - 24 + 1;
        if (length is < 1 or > 8 || data.Length < length)
        {
            return false;
        }

        size = (ulong)(data[0] & (0xFF >> length));
        var allOnes = size == (ulong)(0xFF >> length);
        for (var i = 1; i < length; i++)
        {
            size = (size << 8) | data[i];
            allOnes &= data[i] == 0xFF;
        }

        unknown = allOnes;
        return true;
    }

    private static ulong? Unsigned(ReadOnlySpan<byte> value)
    {
        if (value.Length is 0 or > 8)
        {
            return value.Length == 0 ? 0 : null;
        }

        ulong v = 0;
        foreach (var x in value)
        {
            v = (v << 8) | x;
        }

        return v;
    }

    private static double? Float(ReadOnlySpan<byte> value) => value.Length switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(value),
        8 => BinaryPrimitives.ReadDoubleBigEndian(value),
        _ => null,
    };
}
