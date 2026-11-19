using System.Buffers.Binary;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// EXIF and XMP inside HEIF/HEIC/AVIF (Phase 13.2). Both are items of the top-level <c>meta</c> box: <c>iinf</c>/<c>infe</c> name the
/// item type (<c>Exif</c>, or <c>mime</c> with content type <c>application/rdf+xml</c>), <c>iloc</c> says where its bytes are (file
/// offsets or inside <c>idat</c>). Only these boxes are read; pictures are decoded by WIC as before. Every size, count and offset is
/// checked; an item spread over more than <see cref="MaxExtents"/> extents or larger than one metadata block is not read.
/// </summary>
internal static class HeifMetadata
{
    private const int MaxExtents = 16;
    private const int MaxMetaBytes = 1024 * 1024;

    public static void Read(BoundedReader file, MetadataBuilder b)
    {
        // The meta box is a top-level box, normally right after ftyp.
        long at = 0;
        byte[]? meta = null;
        long metaAt = 0;
        while (at + 8 <= file.Length && b.Visit())
        {
            if (Header(file, at, file.Length, b) is not { } box)
            {
                return;
            }

            if (box.Type == "meta")
            {
                if (box.End - box.DataAt > MaxMetaBytes)
                {
                    b.Note(MediaIssues.MetadataLimitReached);
                    return;
                }

                meta = file.ReadAt(box.DataAt, box.End - box.DataAt, b);
                metaAt = box.DataAt;
                break;
            }

            at = box.End; // other top-level boxes (ftyp, mdat, free) are skipped by their size
        }

        if (meta is null || meta.Length < 4)
        {
            return;
        }

        var items = new Dictionary<uint, string>(); // item id → "Exif" or "xmp"
        Dictionary<uint, Location>? locations = null;
        (long Offset, long Length)? idat = null;
        var span = meta.AsSpan(4); // full box: version + flags
        var offset = 4;
        while (span.Length >= 8 && b.Visit())
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(span);
            var type = System.Text.Encoding.Latin1.GetString(span.Slice(4, 4));
            if (size < 8 || size > span.Length)
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var body = span[8..(int)size];
            switch (type)
            {
                case "iinf":
                    ItemInfo(body, items, b);
                    break;
                case "iloc":
                    locations = ItemLocations(body, b);
                    break;
                case "idat":
                    idat = (metaAt + offset + 8, body.Length);
                    break;
            }

            span = span[(int)size..];
            offset += (int)size;
        }

        if (locations is null)
        {
            return;
        }

        foreach (var (id, kind) in items.OrderBy(i => i.Value == "Exif" ? 0 : 1))
        {
            if (!locations.TryGetValue(id, out var location) || Bytes(file, location, idat, b) is not { } data)
            {
                continue;
            }

            if (kind == "Exif")
            {
                // A 4-byte offset to the TIFF header (after an optional "Exif\0\0"), then the TIFF structure.
                if (data.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(data) is var skip && skip <= data.Length - 4)
                {
                    ExifReader.Read(data.AsSpan(4 + (int)skip), b);
                }
                else
                {
                    b.Note(MediaIssues.MalformedMetadata);
                }
            }
            else
            {
                XmpReader.Read(data, b);
            }
        }
    }

    private readonly record struct Box(string Type, long DataAt, long End);

    private readonly record struct Location(int Method, long BaseOffset, (long Offset, long Length)[] Extents);

    private static Box? Header(BoundedReader file, long at, long limit, MetadataBuilder b)
    {
        if (file.ReadAt(at, 8, b) is not { } head)
        {
            return null;
        }

        long size = BinaryPrimitives.ReadUInt32BigEndian(head);
        var type = System.Text.Encoding.Latin1.GetString(head, 4, 4);
        var dataAt = at + 8;
        if (size == 1)
        {
            if (file.ReadAt(at + 8, 8, b) is not { } large)
            {
                return null;
            }

            size = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(large), long.MaxValue);
            dataAt += 8;
        }
        else if (size == 0)
        {
            size = limit - at;
        }

        if (size < dataAt - at || at + size > limit)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return null;
        }

        return new Box(type, dataAt, at + size);
    }

    private static void ItemInfo(ReadOnlySpan<byte> body, Dictionary<uint, string> items, MetadataBuilder b)
    {
        if (body.Length < 6)
        {
            return;
        }

        var version = body[0];
        var count = version == 0 ? BinaryPrimitives.ReadUInt16BigEndian(body[4..]) : BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
        var rest = body[(version == 0 ? 6 : 8)..];
        for (uint i = 0; i < count && rest.Length >= 8 && b.Visit(); i++)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(rest);
            if (size < 8 || size > rest.Length)
            {
                b.Note(MediaIssues.MalformedMetadata);
                return;
            }

            var entry = rest[..(int)size];
            rest = rest[(int)size..];
            if (!entry.Slice(4, 4).SequenceEqual("infe"u8) || entry.Length < 12 || entry[8] < 2)
            {
                continue; // versions 0 and 1 have no item type
            }

            var v = entry[8];
            var p = entry[12..];
            uint id;
            if (v == 2 && p.Length >= 8)
            {
                id = BinaryPrimitives.ReadUInt16BigEndian(p);
                p = p[4..]; // id, protection index
            }
            else if (v >= 3 && p.Length >= 10)
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(p);
                p = p[6..];
            }
            else
            {
                continue;
            }

            var itemType = p[..4];
            if (itemType.SequenceEqual("Exif"u8))
            {
                items.TryAdd(id, "Exif");
            }
            else if (itemType.SequenceEqual("mime"u8))
            {
                // item_name\0 content_type\0 …
                var names = p[4..];
                var nameEnd = names.IndexOf((byte)0);
                if (nameEnd >= 0)
                {
                    var contentType = MetadataBuilder.Latin1(names[(nameEnd + 1)..]);
                    if (contentType.Equals("application/rdf+xml", StringComparison.OrdinalIgnoreCase))
                    {
                        items.TryAdd(id, "xmp");
                    }
                }
            }
        }
    }

    private static Dictionary<uint, Location>? ItemLocations(ReadOnlySpan<byte> body, MetadataBuilder b)
    {
        if (body.Length < 8)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return null;
        }

        var version = body[0];
        var offsetSize = body[4] >> 4;
        var lengthSize = body[4] & 0xF;
        var baseSize = body[5] >> 4;
        var indexSize = version is 1 or 2 ? body[5] & 0xF : 0;
        if (!Valid(offsetSize) || !Valid(lengthSize) || !Valid(baseSize) || !Valid(indexSize) || version > 2)
        {
            b.Note(MediaIssues.MalformedMetadata);
            return null;
        }

        var p = body[6..];
        uint count;
        if (version < 2)
        {
            if (p.Length < 2)
            {
                return null;
            }

            count = BinaryPrimitives.ReadUInt16BigEndian(p);
            p = p[2..];
        }
        else
        {
            if (p.Length < 4)
            {
                return null;
            }

            count = BinaryPrimitives.ReadUInt32BigEndian(p);
            p = p[4..];
        }

        var result = new Dictionary<uint, Location>();
        for (uint i = 0; i < count && b.Visit(); i++)
        {
            if (!Take(ref p, version < 2 ? 2 : 4, out var id))
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            var method = 0;
            if (version is 1 or 2)
            {
                if (!Take(ref p, 2, out var m))
                {
                    break;
                }

                method = (int)(m & 0xF);
            }

            if (!Take(ref p, 2, out _) || !Take(ref p, baseSize, out var baseOffset) || !Take(ref p, 2, out var extentCount))
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            var extents = new List<(long, long)>();
            for (var e = 0UL; e < extentCount; e++)
            {
                if ((indexSize > 0 && !Take(ref p, indexSize, out _)) || !Take(ref p, offsetSize, out var o) || !Take(ref p, lengthSize, out var l))
                {
                    b.Note(MediaIssues.TruncatedMetadata);
                    return result;
                }

                extents.Add(((long)Math.Min(o, long.MaxValue), (long)Math.Min(l, long.MaxValue)));
            }

            if (extents.Count is > 0 and <= MaxExtents)
            {
                result.TryAdd((uint)id, new Location(method, (long)Math.Min(baseOffset, long.MaxValue), [.. extents]));
            }
            else if (extents.Count > MaxExtents)
            {
                b.Note(MediaIssues.MetadataLimitReached);
            }
        }

        return result;

        static bool Valid(int size) => size is 0 or 4 or 8;
    }

    private static bool Take(ref ReadOnlySpan<byte> p, int size, out ulong value)
    {
        value = 0;
        if (p.Length < size)
        {
            return false;
        }

        value = size switch
        {
            0 => 0,
            2 => BinaryPrimitives.ReadUInt16BigEndian(p),
            4 => BinaryPrimitives.ReadUInt32BigEndian(p),
            _ => BinaryPrimitives.ReadUInt64BigEndian(p),
        };
        p = p[size..];
        return true;
    }

    /// <summary>The item's bytes (all extents joined), or null when they do not fit the file, idat or the block limit.</summary>
    private static byte[]? Bytes(BoundedReader file, Location location, (long Offset, long Length)? idat, MetadataBuilder b)
    {
        if (location.Method is not (0 or 1) || (location.Method == 1 && idat is null))
        {
            return null; // construction method 2 (item references) is not used for metadata
        }

        long total = 0;
        foreach (var (_, length) in location.Extents)
        {
            total += length;
            if (length <= 0 || total > MediaLimits.MaxMetadataBlockBytes)
            {
                b.Note(length <= 0 ? MediaIssues.MalformedMetadata : MediaIssues.MetadataLimitReached);
                return null;
            }
        }

        var data = new byte[total];
        var written = 0;
        foreach (var (offset, length) in location.Extents)
        {
            long start;
            if (location.Method == 1)
            {
                var (idatAt, idatLength) = idat!.Value;
                var relative = location.BaseOffset + offset;
                if (relative < 0 || relative + length > idatLength)
                {
                    b.Note(MediaIssues.MalformedMetadata);
                    return null;
                }

                start = idatAt + relative;
            }
            else
            {
                start = location.BaseOffset + offset;
            }

            if (start < 0 || file.ReadAt(start, length, b) is not { } part)
            {
                return null;
            }

            part.CopyTo(data, written);
            written += part.Length;
        }

        return data;
    }
}
