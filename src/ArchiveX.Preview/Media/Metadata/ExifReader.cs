using System.Buffers.Binary;
using System.Globalization;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// Reads the EXIF facts ArchiveX records from a TIFF-structured block (JPEG APP1 "Exif", PNG eXIf, WebP EXIF, or a TIFF file's
/// own header): camera make/model, lens, exposure, aperture, ISO, focal lengths, orientation, capture time (+ offset and
/// sub-seconds) and GPS position. Everything is bounds-checked against the block: offsets outside it, impossible counts, loops
/// between IFDs and oversized values are ignored and noted as <see cref="MediaIssues.MalformedMetadata"/>. Serial numbers,
/// owner names and maker notes are never read.
/// </summary>
internal static class ExifReader
{
    private const ushort Make = 0x010F;
    private const ushort Model = 0x0110;
    private const ushort OrientationTag = 0x0112;
    private const ushort ExifPointer = 0x8769;
    private const ushort GpsPointer = 0x8825;
    private const ushort ExposureTime = 0x829A;
    private const ushort FNumberTag = 0x829D;
    private const ushort IsoTag = 0x8827;
    private const ushort DateTimeOriginal = 0x9003;
    private const ushort DateTimeDigitized = 0x9004;
    private const ushort OffsetTimeOriginal = 0x9011;
    private const ushort OffsetTimeDigitized = 0x9012;
    private const ushort SubSecTimeOriginal = 0x9291;
    private const ushort FocalLength = 0x920A;
    private const ushort FocalLength35 = 0xA405;
    private const ushort LensMake = 0xA433;
    private const ushort LensModel = 0xA434;
    private const int MaxEntriesPerIfd = 1000;
    private const int MaxTextBytes = 1024;

    public static void Read(ReadOnlySpan<byte> tiff, MetadataBuilder b)
    {
        if (tiff.Length < 8)
        {
            b.Note(MediaIssues.TruncatedMetadata);
            return;
        }

        bool little;
        if (tiff[0] == 'I' && tiff[1] == 'I')
        {
            little = true;
        }
        else if (tiff[0] == 'M' && tiff[1] == 'M')
        {
            little = false;
        }
        else
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        var block = new Block(tiff, little);
        if (block.U16(2) != 42)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        var visited = new HashSet<long>();
        var ifd0 = block.U32(4);
        var ifd0Entries = ReadIfd(block, ifd0, visited, b);
        if (ifd0Entries is null)
        {
            return;
        }

        string? make = null, model = null;
        long? exif = null, gps = null;
        foreach (var e in ifd0Entries)
        {
            switch (e.Tag)
            {
                case Make:
                    make = block.Ascii(e, b);
                    break;
                case Model:
                    model = block.Ascii(e, b);
                    break;
                case OrientationTag when block.Integer(e) is { } o:
                    if (o is >= 1 and <= 8)
                    {
                        b.Orientation ??= (int)o;
                    }

                    break;
                case ExifPointer:
                    exif = block.Integer(e);
                    break;
                case GpsPointer:
                    gps = block.Integer(e);
                    break;
            }
        }

        b.SetCamera(make, model);
        if (exif is { } exifOffset && ReadIfd(block, exifOffset, visited, b) is { } exifEntries)
        {
            ReadExif(block, exifEntries, b);
        }

        if (gps is { } gpsOffset && ReadIfd(block, gpsOffset, visited, b) is { } gpsEntries)
        {
            ReadGps(block, gpsEntries, b);
        }
    }

    private static void ReadExif(Block block, List<Entry> entries, MetadataBuilder b)
    {
        string? original = null, digitized = null, offsetOriginal = null, offsetDigitized = null, subSec = null, lensMake = null, lensModel = null;
        foreach (var e in entries)
        {
            switch (e.Tag)
            {
                case ExposureTime:
                    b.SetExposure(block.Rational(e));
                    break;
                case FNumberTag:
                    b.SetFNumber(block.Rational(e));
                    break;
                case IsoTag:
                    b.SetIso(block.Integer(e));
                    break;
                case DateTimeOriginal:
                    original = block.Ascii(e, b);
                    break;
                case DateTimeDigitized:
                    digitized = block.Ascii(e, b);
                    break;
                case OffsetTimeOriginal:
                    offsetOriginal = block.Ascii(e, b);
                    break;
                case OffsetTimeDigitized:
                    offsetDigitized = block.Ascii(e, b);
                    break;
                case SubSecTimeOriginal:
                    subSec = block.Ascii(e, b);
                    break;
                case FocalLength:
                    b.SetFocalLength(block.Rational(e));
                    break;
                case FocalLength35:
                    b.SetFocalLength35(block.Integer(e));
                    break;
                case LensMake:
                    lensMake = block.Ascii(e, b);
                    break;
                case LensModel:
                    lensModel = block.Ascii(e, b);
                    break;
            }
        }

        if (ParseDateTime(original) is { } taken)
        {
            b.SetTaken(taken, ParseOffset(offsetOriginal), TakenSource.ExifOriginal);
            if (subSec is { Length: > 0 } s && s.Trim() is { Length: > 0 } digits && digits.All(char.IsAsciiDigit))
            {
                var ms = int.Parse((digits + "00")[..3], CultureInfo.InvariantCulture);
                b.AddSubSeconds(ms, TakenSource.ExifOriginal);
            }
        }
        else if (ParseDateTime(digitized) is { } digitizedTime)
        {
            b.SetTaken(digitizedTime, ParseOffset(offsetDigitized), TakenSource.ExifDigitized);
        }

        var lens = lensModel is null ? null
            : lensMake is null || lensModel.StartsWith(lensMake, StringComparison.OrdinalIgnoreCase) ? lensModel
            : lensMake + " " + lensModel;
        b.SetLens(lens);
    }

    private static void ReadGps(Block block, List<Entry> entries, MetadataBuilder b)
    {
        string? latRef = null, lonRef = null, status = null;
        double? lat = null, lon = null, alt = null;
        var altBelow = false;
        foreach (var e in entries)
        {
            switch (e.Tag)
            {
                case 1:
                    latRef = block.Ascii(e, b);
                    break;
                case 2:
                    lat = block.Degrees(e);
                    break;
                case 3:
                    lonRef = block.Ascii(e, b);
                    break;
                case 4:
                    lon = block.Degrees(e);
                    break;
                case 5:
                    altBelow = block.Integer(e) == 1;
                    break;
                case 6:
                    alt = block.Rational(e);
                    break;
                case 9:
                    status = block.Ascii(e, b);
                    break;
            }
        }

        if (status == "V" || lat is not { } la || lon is not { } lo || la > 90 || lo > 180)
        {
            return; // "V" = void measurement; incomplete positions are not recorded
        }

        if (latRef is not ("N" or "S") || lonRef is not ("E" or "W"))
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        b.SetLocation(latRef == "S" ? -la : la, lonRef == "W" ? -lo : lo, alt is { } a ? (altBelow ? -a : a) : null);
    }

    /// <summary>"YYYY:MM:DD HH:MM:SS" (also with '-' date separators or a 'T'); blank or zeroed values are absent.</summary>
    internal static DateTime? ParseDateTime(string? value)
    {
        if (value is null || value.Length < 19)
        {
            return null;
        }

        var s = value[..19].Replace('-', ':').Replace('T', ' ');
        return DateTime.TryParseExact(s, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    /// <summary>"+02:00" / "-05:30" → minutes.</summary>
    internal static int? ParseOffset(string? value)
    {
        if (value is not { Length: >= 6 } || value[0] is not ('+' or '-') || value[3] != ':'
            || !int.TryParse(value.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(value.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m) || h > 18 || m > 59)
        {
            return null;
        }

        return (value[0] == '-' ? -1 : 1) * (h * 60 + m);
    }

    private static List<Entry>? ReadIfd(Block block, long offset, HashSet<long> visited, MetadataBuilder b)
    {
        if (offset < 8 || offset + 2 > block.Length || !visited.Add(offset))
        {
            b.Note(MediaIssues.MalformedMetadata);
            return null;
        }

        var count = block.U16((int)offset);
        if (count == 0 || count > MaxEntriesPerIfd || offset + 2 + count * 12L > block.Length)
        {
            b.Note(count == 0 ? MediaIssues.None : MediaIssues.MalformedMetadata);
            if (offset + 2 + count * 12L > block.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
            }

            return null;
        }

        var entries = new List<Entry>(count);
        for (var i = 0; i < count; i++)
        {
            if (!b.Visit())
            {
                break;
            }

            var at = (int)offset + 2 + i * 12;
            entries.Add(new Entry(block.U16(at), block.U16(at + 2), block.U32(at + 4), at + 8));
        }

        return entries;
    }

    private readonly record struct Entry(ushort Tag, ushort Type, long Count, int ValueField);

    /// <summary>The TIFF block with its byte order; every read is bounds-checked (out of range → null / 0).</summary>
    private readonly ref struct Block(ReadOnlySpan<byte> data, bool little)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Length => _data.Length;

        public ushort U16(int at) =>
            at < 0 || at + 2 > _data.Length ? (ushort)0
            : little ? BinaryPrimitives.ReadUInt16LittleEndian(_data[at..]) : BinaryPrimitives.ReadUInt16BigEndian(_data[at..]);

        public uint U32(int at) =>
            at < 0 || at + 4 > _data.Length ? 0u
            : little ? BinaryPrimitives.ReadUInt32LittleEndian(_data[at..]) : BinaryPrimitives.ReadUInt32BigEndian(_data[at..]);

        private static int Size(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => 1, // BYTE, ASCII, SBYTE, UNDEFINED
            3 or 8 => 2, // SHORT, SSHORT
            4 or 9 or 11 => 4, // LONG, SLONG, FLOAT
            5 or 10 or 12 => 8, // RATIONAL, SRATIONAL, DOUBLE
            _ => 0,
        };

        /// <summary>Where the entry's values start and how many bytes they take; null when impossible.</summary>
        private (int Start, int Bytes)? Values(Entry e)
        {
            var size = Size(e.Type);
            if (size == 0 || e.Count is <= 0 or > 1_000_000)
            {
                return null;
            }

            var bytes = size * e.Count;
            if (bytes <= 4)
            {
                return (e.ValueField, (int)bytes);
            }

            long start = U32(e.ValueField);
            return start + bytes <= _data.Length ? ((int)start, (int)bytes) : null;
        }

        public long? Integer(Entry e)
        {
            if (Values(e) is not { } v)
            {
                return null;
            }

            return e.Type switch
            {
                1 or 7 => _data[v.Start],
                3 => U16(v.Start),
                4 => U32(v.Start),
                _ => null,
            };
        }

        public double? Rational(Entry e, int index = 0)
        {
            if (e.Type is not (5 or 10) || Values(e) is not { } v || index >= e.Count)
            {
                return null;
            }

            var at = v.Start + index * 8;
            double num = e.Type == 5 ? U32(at) : (int)U32(at);
            double den = e.Type == 5 ? U32(at + 4) : (int)U32(at + 4);
            return den == 0 ? null : num / den;
        }

        /// <summary>Three rationals (degrees, minutes, seconds) → decimal degrees; null when any part is impossible.</summary>
        public double? Degrees(Entry e)
        {
            if (e.Count < 3 || Rational(e, 0) is not { } d || Rational(e, 1) is not { } m || Rational(e, 2) is not { } s
                || d < 0 || m is < 0 or >= 60 || s is < 0 or >= 60)
            {
                return null;
            }

            return d + m / 60 + s / 3600;
        }

        public string? Ascii(Entry e, MetadataBuilder b)
        {
            if (e.Type is not (2 or 7 or 1))
            {
                return null;
            }

            if (Values(e) is not { } v)
            {
                b.Note(MediaIssues.MalformedMetadata); // impossible count, or values outside the block
                return null;
            }

            if (v.Bytes > MaxTextBytes)
            {
                b.Note(MediaIssues.MetadataLimitReached);
            }

            return MediaLimits.CleanText(MetadataBuilder.Utf8(_data.Slice(v.Start, Math.Min(v.Bytes, MaxTextBytes))));
        }
    }
}
