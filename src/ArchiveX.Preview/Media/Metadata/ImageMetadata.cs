using System.Buffers.Binary;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// Random-access reads from a read-only stream with hard bounds: never past the end, never more than
/// <see cref="MediaLimits.MaxMetadataBlockBytes"/> per read. A read that does not fit returns null.
/// </summary>
internal sealed class BoundedReader(Stream stream)
{
    public long Length { get; } = stream.Length;

    public byte[]? ReadAt(long offset, long count, MetadataBuilder? b = null)
    {
        if (offset < 0 || count < 0 || offset > Length)
        {
            b?.Note(MediaIssues.MalformedMetadata);
            return null;
        }

        if (count > MediaLimits.MaxMetadataBlockBytes)
        {
            b?.Note(MediaIssues.MetadataLimitReached);
            return null;
        }

        if (offset + count > Length)
        {
            b?.Note(MediaIssues.TruncatedMetadata);
            return null;
        }

        var buffer = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>Up to <paramref name="count"/> bytes from <paramref name="offset"/> (fewer at the end of the file).</summary>
    public byte[] ReadUpTo(long offset, int count)
    {
        if (offset >= Length || offset < 0)
        {
            return [];
        }

        var buffer = new byte[(int)Math.Min(count, Length - offset)];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }
}

/// <summary>
/// Walks the metadata containers of image formats (structure only — pixels are decoded by WIC): JPEG segments up to the first
/// scan, PNG and WebP chunks, the TIFF header. EXIF first, then XMP, then IPTC (first value wins). Also reads the stored bit
/// depth, alpha presence and ICC profile name where the format header states them.
/// </summary>
internal static class ImageMetadata
{
    private const int MaxTiffBytes = 1024 * 1024;

    public static void Read(BoundedReader file, ContentFormat format, MetadataBuilder b)
    {
        switch (format)
        {
            case ContentFormat.Jpeg:
                Jpeg(file, b);
                break;
            case ContentFormat.Png:
                Png(file, b);
                break;
            case ContentFormat.Webp:
                Webp(file, b);
                break;
            case ContentFormat.Tiff:
                ExifReader.Read(file.ReadUpTo(0, MaxTiffBytes), b);
                break;
            case ContentFormat.Heif:
                HeifMetadata.Read(file, b); // Phase 13.2: EXIF/XMP items (HEIC, AVIF)
                break;
            case ContentFormat.Gif:
                var gif = file.ReadUpTo(0, 13);
                if (gif.Length == 13 && (gif[10] & 0x80) != 0)
                {
                    b.BitDepth ??= (gif[10] & 0x07) + 1; // global color table: bits per pixel
                }

                break;
            case ContentFormat.Bmp:
                var bmp = file.ReadUpTo(0, 30);
                if (bmp.Length == 30 && BinaryPrimitives.ReadUInt16LittleEndian(bmp.AsSpan(28)) is var bits and > 0 and <= 64)
                {
                    b.BitDepth ??= bits;
                }

                break;
        }
    }

    private static void Jpeg(BoundedReader file, MetadataBuilder b)
    {
        b.HasAlpha ??= false;
        long at = 2; // after SOI
        byte[]? exif = null, xmp = null, iptc = null;
        while (at + 4 <= file.Length && b.Visit())
        {
            var head = file.ReadAt(at, 4, b);
            if (head is null || head[0] != 0xFF)
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var marker = head[1];
            if (marker == 0xFF)
            {
                at++; // fill byte
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                break; // end of image / start of scan: no metadata after this point is read
            }

            if (marker is >= 0xD0 and <= 0xD7 or 0x01)
            {
                at += 2;
                continue;
            }

            var length = (head[2] << 8) | head[3];
            if (length < 2)
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var dataAt = at + 4;
            var dataLength = length - 2;
            if (marker is 0xE1 or 0xED or 0xE2 || IsStartOfFrame(marker))
            {
                var data = file.ReadAt(dataAt, dataLength, b);
                if (data is null)
                {
                    break;
                }

                if (marker == 0xE1 && data.AsSpan().StartsWith("Exif\0\0"u8))
                {
                    exif ??= data[6..];
                }
                else if (marker == 0xE1 && data.AsSpan().StartsWith("http://ns.adobe.com/xap/1.0/\0"u8))
                {
                    xmp ??= data[29..];
                }
                else if (marker == 0xED && data.AsSpan().StartsWith("Photoshop 3.0\0"u8))
                {
                    iptc ??= data[14..];
                }
                else if (marker == 0xE2 && data.AsSpan().StartsWith("ICC_PROFILE\0"u8) && data.Length > 14)
                {
                    b.SetColorProfile(IccDescription(data.AsSpan(14)));
                }
                else if (IsStartOfFrame(marker) && data.Length >= 6)
                {
                    b.BitDepth ??= data[0] * data[5]; // sample precision × components
                }
            }

            at = dataAt + dataLength;
        }

        if (exif is not null)
        {
            ExifReader.Read(exif, b);
        }

        if (xmp is not null)
        {
            XmpReader.Read(xmp, b);
        }

        if (iptc is not null)
        {
            IptcReader.ReadPhotoshop(iptc, b);
        }
    }

    private static bool IsStartOfFrame(byte marker) => marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC);

    private static void Png(BoundedReader file, MetadataBuilder b)
    {
        long at = 8;
        byte[]? exif = null, xmp = null;
        var colorType = -1;
        var transparency = false;
        while (at + 8 <= file.Length && b.Visit())
        {
            var head = file.ReadAt(at, 8, b);
            if (head is null)
            {
                break;
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(head);
            var type = System.Text.Encoding.ASCII.GetString(head, 4, 4);
            var dataAt = at + 8;
            if (length > int.MaxValue || dataAt + length + 4 > file.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            switch (type)
            {
                case "IHDR" when length >= 13 && file.ReadAt(dataAt, 13, b) is { } ihdr:
                    colorType = ihdr[9];
                    var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
                    if (channels > 0)
                    {
                        b.BitDepth ??= ihdr[8] * channels;
                    }

                    break;
                case "tRNS":
                    transparency = true;
                    break;
                case "eXIf":
                    exif ??= file.ReadAt(dataAt, length, b);
                    break;
                case "iTXt" when length < MediaLimits.MaxMetadataBlockBytes:
                    var itxt = file.ReadAt(dataAt, length, b);
                    if (itxt is not null && itxt.AsSpan().StartsWith("XML:com.adobe.xmp\0"u8))
                    {
                        // keyword\0, compression flag, method, language\0, translated keyword\0, text (uncompressed only)
                        var span = itxt.AsSpan(18);
                        if (span.Length > 2 && span[0] == 0)
                        {
                            span = span[2..];
                            var lang = span.IndexOf((byte)0);
                            if (lang >= 0)
                            {
                                span = span[(lang + 1)..];
                                var translated = span.IndexOf((byte)0);
                                if (translated >= 0)
                                {
                                    xmp ??= span[(translated + 1)..].ToArray();
                                }
                            }
                        }
                    }

                    break;
                case "iCCP" when length >= 2:
                    var name = file.ReadUpTo(dataAt, (int)Math.Min(length, 80));
                    b.SetColorProfile(MetadataBuilder.Latin1(name));
                    break;
                case "IEND":
                    at = file.Length;
                    continue;
            }

            at = dataAt + length + 4; // data + CRC
        }

        b.HasAlpha ??= colorType switch { 4 or 6 => true, 0 or 2 or 3 => transparency, _ => null };
        if (exif is not null)
        {
            // Some writers keep the APP1 "Exif\0\0" prefix inside eXIf.
            ExifReader.Read(exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif.AsSpan(6) : exif, b);
        }

        if (xmp is not null)
        {
            XmpReader.Read(xmp, b);
        }
    }

    private static void Webp(BoundedReader file, MetadataBuilder b)
    {
        long at = 12;
        byte[]? exif = null, xmp = null;
        while (at + 8 <= file.Length && b.Visit())
        {
            var head = file.ReadAt(at, 8, b);
            if (head is null)
            {
                break;
            }

            var type = System.Text.Encoding.ASCII.GetString(head, 0, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(4));
            var dataAt = at + 8;
            if (dataAt + length > file.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            switch (type)
            {
                case "VP8X" when length >= 10 && file.ReadAt(dataAt, 10, b) is { } vp8x:
                    b.HasAlpha ??= (vp8x[0] & 0x10) != 0;
                    break;
                case "EXIF":
                    exif ??= file.ReadAt(dataAt, length, b);
                    break;
                case "XMP ":
                    xmp ??= file.ReadAt(dataAt, length, b);
                    break;
                case "ICCP":
                    b.SetColorProfile(null);
                    break;
            }

            at = dataAt + length + (length & 1);
        }

        if (exif is not null)
        {
            ExifReader.Read(exif.AsSpan().StartsWith("Exif\0\0"u8) ? exif.AsSpan(6) : exif, b);
        }

        if (xmp is not null)
        {
            XmpReader.Read(xmp, b);
        }
    }

    /// <summary>The profile description ('desc' tag, v2 text or v4 'mluc') from the first ICC chunk; null when not readable.</summary>
    internal static string? IccDescription(ReadOnlySpan<byte> chunk)
    {
        // chunk: sequence number, count, then the profile (128-byte header, tag count, tag table).
        if (chunk.Length < 2 + 132)
        {
            return null;
        }

        var profile = chunk[2..];
        var tags = BinaryPrimitives.ReadUInt32BigEndian(profile[128..]);
        for (var i = 0; i < Math.Min(tags, 100u); i++)
        {
            var entry = 132 + i * 12;
            if (entry + 12 > profile.Length)
            {
                return null;
            }

            if (!profile.Slice(entry, 4).SequenceEqual("desc"u8))
            {
                continue;
            }

            var offset = BinaryPrimitives.ReadUInt32BigEndian(profile[(entry + 4)..]);
            var size = BinaryPrimitives.ReadUInt32BigEndian(profile[(entry + 8)..]);
            if (offset + (long)size > profile.Length || size < 12)
            {
                return null;
            }

            var tag = profile.Slice((int)offset, (int)size);
            if (tag.StartsWith("desc"u8))
            {
                var count = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
                return count > 0 && 12 + count <= tag.Length ? MetadataBuilder.Latin1(tag.Slice(12, (int)count)) : null;
            }

            if (tag.StartsWith("mluc"u8) && tag.Length >= 28)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(tag[20..]);
                var at = BinaryPrimitives.ReadUInt32BigEndian(tag[24..]);
                return at + (long)length <= tag.Length ? System.Text.Encoding.BigEndianUnicode.GetString(tag.Slice((int)at, (int)length)) : null;
            }

            return null;
        }

        return null;
    }
}
