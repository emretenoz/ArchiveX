using System.Buffers.Binary;
using System.Text;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// ASF (WMV, WMA; Phase 13.2): the header object's children only. Read: File Properties (play duration minus preroll, creation date),
/// Stream Properties (which track kinds exist), Content Description (title, author) and Extended Content Description (WM/AlbumTitle,
/// WM/AlbumArtist, WM/Genre, WM/Year, WM/TrackNumber, WM/PartOfSet; WM/Picture only as "has a cover"). The header is read once,
/// at most one metadata block; every length is checked against its object.
/// </summary>
internal static class AsfTags
{
    private static readonly Guid HeaderObject = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid FileProperties = new("8CABDCA1-A947-11CF-8EE4-00C00C205365");
    private static readonly Guid StreamProperties = new("B7DC0791-A9B7-11CF-8EE6-00C00C205365");
    private static readonly Guid ContentDescription = new("75B22633-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid ExtendedContentDescription = new("D2D0A440-E307-11D2-97F0-00A0C95EA850");
    private static readonly Guid AudioMedia = new("F8699E40-5B4D-11CF-A8FD-00805F5C442B");
    private static readonly Guid VideoMedia = new("BC19EFC0-5B4D-11CF-A8FD-00805F5C442B");

    public static void Read(BoundedReader file, MetadataBuilder b)
    {
        if (file.ReadAt(0, 30, b) is not { } head || new Guid(head.AsSpan(0, 16)) != HeaderObject)
        {
            return;
        }

        var size = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(16));
        if (size < 30 || size > (ulong)file.Length)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        if (size > MediaLimits.MaxMetadataBlockBytes)
        {
            b.Note(MediaIssues.MetadataLimitReached);
            return;
        }

        if (file.ReadAt(0, (long)size, b) is not { } header)
        {
            return;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24));
        var rest = header.AsSpan(30);
        for (uint i = 0; i < count && rest.Length >= 24 && b.Visit(); i++)
        {
            var id = new Guid(rest[..16]);
            var length = BinaryPrimitives.ReadUInt64LittleEndian(rest[16..]);
            if (length < 24 || length > (ulong)rest.Length)
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var body = rest[24..(int)length];
            if (id == FileProperties)
            {
                File(body, b);
            }
            else if (id == StreamProperties && body.Length >= 16)
            {
                var kind = new Guid(body[..16]);
                if (kind == VideoMedia)
                {
                    b.HasVideoTrack = true;
                }
                else if (kind == AudioMedia)
                {
                    b.HasAudioTrack = true;
                }
            }
            else if (id == ContentDescription)
            {
                Content(body, b);
            }
            else if (id == ExtendedContentDescription)
            {
                Extended(body, b);
            }

            rest = rest[(int)length..];
        }
    }

    private static void File(ReadOnlySpan<byte> body, MetadataBuilder b)
    {
        if (body.Length < 80)
        {
            b.Note(MediaIssues.TruncatedMetadata);
            return;
        }

        var created = BinaryPrimitives.ReadInt64LittleEndian(body[24..]);
        var play = BinaryPrimitives.ReadUInt64LittleEndian(body[40..]);
        var preroll = BinaryPrimitives.ReadUInt64LittleEndian(body[56..]);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(body[64..]);
        var broadcast = (flags & 1) != 0; // dates and durations are not valid while broadcasting
        if (!broadcast && play > preroll * 10_000 && play - (preroll * 10_000) is var duration && duration < (ulong)TimeSpan.FromDays(3650).Ticks)
        {
            b.Duration ??= TimeSpan.FromTicks((long)duration);
        }

        // FILETIME, UTC. 1980 or later: encoders that write no date leave 0 (1601).
        if (!broadcast && created > new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToFileTimeUtc() && created < DateTime.MaxValue.ToFileTimeUtc())
        {
            b.SetTaken(DateTime.FromFileTimeUtc(created), 0, TakenSource.ContainerUtc);
        }
    }

    private static void Content(ReadOnlySpan<byte> body, MetadataBuilder b)
    {
        if (body.Length < 10)
        {
            return;
        }

        var title = BinaryPrimitives.ReadUInt16LittleEndian(body);
        var author = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        var text = body[10..];
        if (title > text.Length || author > text.Length - title)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return;
        }

        b.SetTitle(Utf16(text[..title]));
        b.SetArtist(Utf16(text.Slice(title, author)));
    }

    private static void Extended(ReadOnlySpan<byte> body, MetadataBuilder b)
    {
        if (body.Length < 2)
        {
            return;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(body);
        var p = body[2..];
        for (var i = 0; i < count && b.Visit(); i++)
        {
            if (p.Length < 2)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                return;
            }

            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(p);
            if (p.Length < 2 + nameLength + 4)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                return;
            }

            var name = Utf16(p.Slice(2, nameLength));
            var type = BinaryPrimitives.ReadUInt16LittleEndian(p[(2 + nameLength)..]);
            var valueLength = BinaryPrimitives.ReadUInt16LittleEndian(p[(4 + nameLength)..]);
            if (p.Length < 6 + nameLength + valueLength)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                return;
            }

            var value = p.Slice(6 + nameLength, valueLength);
            p = p[(6 + nameLength + valueLength)..];
            var text = type switch
            {
                0 => Utf16(value),
                3 when value.Length == 4 => BinaryPrimitives.ReadUInt32LittleEndian(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                4 when value.Length == 8 => BinaryPrimitives.ReadUInt64LittleEndian(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                5 when value.Length == 2 => BinaryPrimitives.ReadUInt16LittleEndian(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            };
            switch (name)
            {
                case "WM/Picture" when type == 1 && valueLength > 0:
                    b.HasCover ??= true;
                    break;
                case "WM/AlbumTitle":
                    b.SetAlbum(text);
                    break;
                case "WM/AlbumArtist":
                    b.SetArtist(text); // the Content Description author wins when present
                    break;
                case "WM/Genre":
                    b.SetGenre(AudioTags.Genre(text));
                    break;
                case "WM/Year" or "WM/OriginalReleaseYear":
                    b.SetYear(text);
                    break;
                case "WM/TrackNumber":
                    b.SetTrack(text);
                    break;
                case "WM/Track" when text is not null && int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var zeroBased):
                    b.SetTrack((zeroBased + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)); // the older tag counts from 0
                    break;
            }
        }
    }

    /// <summary>UTF-16LE text up to the first NUL; an odd byte at the end is dropped.</summary>
    private static string Utf16(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        var end = text.IndexOf('\0', StringComparison.Ordinal);
        return end >= 0 ? text[..end] : text;
    }
}
