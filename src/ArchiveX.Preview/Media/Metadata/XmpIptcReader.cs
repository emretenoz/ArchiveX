using System.Globalization;
using System.Text;
using System.Xml;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// XMP packets (RDF/XML) read with a locked-down <see cref="XmlReader"/>: no DTD, no external resolver, at most
/// <see cref="MediaLimits.MaxMetadataBlockBytes"/> characters. Recorded: capture time (photoshop:DateCreated, xmp:CreateDate,
/// exif:DateTimeOriginal), title (dc:title), keywords (dc:subject), camera (tiff:Make/Model), lens (aux:Lens, exifEX:LensModel)
/// and the GPS position (exif:GPSLatitude/Longitude). EXIF values read before win. Descriptions and creator names are not read.
/// </summary>
internal static class XmpReader
{
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = MediaLimits.MaxMetadataBlockBytes,
        MaxCharactersFromEntities = 0,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true,
    };

    public static void Read(ReadOnlySpan<byte> packet, MetadataBuilder b)
    {
        if (packet.IsEmpty)
        {
            return;
        }

        if (packet.Length > MediaLimits.MaxMetadataBlockBytes)
        {
            b.Note(MediaIssues.MetadataLimitReached);
            return;
        }

        string? dateCreated = null, createDate = null, original = null, title = null, make = null, model = null, lens = null, lat = null, lon = null;
        try
        {
            using var text = new StringReader(Encoding.UTF8.GetString(packet).TrimEnd('\0', ' ', '\r', '\n'));
            using var reader = XmlReader.Create(text, Settings);
            var path = new Stack<string>();
            while (reader.Read())
            {
                if (!b.Visit())
                {
                    break;
                }

                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        var name = reader.LocalName;
                        if (reader.HasAttributes)
                        {
                            // Simple properties are often written as attributes of rdf:Description.
                            for (var i = 0; i < reader.AttributeCount; i++)
                            {
                                reader.MoveToAttribute(i);
                                Assign(reader.LocalName, reader.Value);
                            }

                            reader.MoveToElement();
                        }

                        if (!reader.IsEmptyElement)
                        {
                            path.Push(name);
                        }

                        break;
                    case XmlNodeType.EndElement:
                        if (path.Count > 0)
                        {
                            path.Pop();
                        }

                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        if (path.Count == 0)
                        {
                            break;
                        }

                        var leaf = path.Peek();
                        var parent = path.Count > 2 ? path.ElementAt(2) : null; // property / container (Alt, Bag, Seq) / li
                        if (leaf == "li" && parent == "subject")
                        {
                            b.AddKeyword(reader.Value);
                        }
                        else if (leaf == "li" && parent == "title")
                        {
                            title ??= reader.Value;
                        }
                        else
                        {
                            Assign(leaf, reader.Value);
                        }

                        break;
                }
            }
        }
        catch (XmlException)
        {
            b.Note(MediaIssues.MalformedMetadata);
        }

        b.SetCamera(make, model);
        b.SetLens(lens);
        b.SetTitle(title);
        foreach (var (value, _) in new[] { (original, 0), (dateCreated, 1), (createDate, 2) })
        {
            if (ParseIso(value) is { } t)
            {
                b.SetTaken(t.Local, t.Offset, TakenSource.Xmp);
                break;
            }
        }

        if (ParseCoordinate(lat, 'N', 'S') is { } la && ParseCoordinate(lon, 'E', 'W') is { } lo)
        {
            b.SetLocation(la, lo, null);
        }

        void Assign(string property, string value)
        {
            switch (property)
            {
                case "DateCreated":
                    dateCreated ??= value;
                    break;
                case "CreateDate":
                    createDate ??= value;
                    break;
                case "DateTimeOriginal":
                    original ??= value;
                    break;
                case "Make":
                    make ??= value;
                    break;
                case "Model":
                    model ??= value;
                    break;
                case "Lens" or "LensModel":
                    lens ??= value;
                    break;
                case "GPSLatitude":
                    lat ??= value;
                    break;
                case "GPSLongitude":
                    lon ??= value;
                    break;
            }
        }
    }

    /// <summary>ISO 8601 as XMP writes it: "2024-05-01", "2024-05-01T10:20", "...:30", "...:30.5", optional "Z" or "+02:00".</summary>
    internal static (DateTime Local, int? Offset)? ParseIso(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 10)
        {
            return null;
        }

        var s = value.Trim();
        int? offset = null;
        var body = s;
        if (s.EndsWith('Z'))
        {
            offset = 0;
            body = s[..^1];
        }
        else if (s.Length > 19 && s[^6] is '+' or '-' && s[^3] == ':')
        {
            offset = ExifReader.ParseOffset(s[^6..]);
            body = s[..^6];
        }

        string[] formats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd"];
        return DateTime.TryParseExact(body, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? (t, offset) : null;
    }

    /// <summary>XMP GPS coordinate "DDD,MM.mmk" or "DDD,MM,SSk" (k = N/S/E/W).</summary>
    internal static double? ParseCoordinate(string? value, char positive, char negative)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 3)
        {
            return null;
        }

        var s = value.Trim();
        var hemisphere = char.ToUpperInvariant(s[^1]);
        if (hemisphere != positive && hemisphere != negative)
        {
            return null;
        }

        var parts = s[..^1].Split(',');
        if (parts.Length is < 2 or > 3
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var m)
            || d < 0 || m is < 0 or >= 60)
        {
            return null;
        }

        var sec = 0.0;
        if (parts.Length == 3 && (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out sec) || sec is < 0 or >= 60))
        {
            return null;
        }

        var degrees = d + m / 60 + sec / 3600;
        return hemisphere == negative ? -degrees : degrees;
    }
}

/// <summary>
/// IPTC-IIM records inside a Photoshop image-resource block (JPEG APP13 "Photoshop 3.0", resource 0x0404): keywords (2:25),
/// object name (2:05) and headline (2:105) as a title fallback, date/time created (2:55 + 2:60). Captions and by-lines are not
/// read. Text is UTF-8 when the envelope says so (1:90 = ESC % G), Latin-1 otherwise.
/// </summary>
internal static class IptcReader
{
    public static void ReadPhotoshop(ReadOnlySpan<byte> block, MetadataBuilder b)
    {
        // Image resource blocks: "8BIM", id (2), Pascal name padded to even, size (4), data padded to even.
        var at = 0;
        while (at + 12 <= block.Length && b.Visit())
        {
            if (!block.Slice(at, 4).SequenceEqual("8BIM"u8))
            {
                b.Note(MediaIssues.MalformedMetadata);
                return;
            }

            var id = (block[at + 4] << 8) | block[at + 5];
            var nameLength = block[at + 6];
            var sizeAt = at + 6 + ((nameLength + 2) & ~1);
            if (sizeAt + 4 > block.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                return;
            }

            var size = (long)(uint)((block[sizeAt] << 24) | (block[sizeAt + 1] << 16) | (block[sizeAt + 2] << 8) | block[sizeAt + 3]);
            var dataAt = sizeAt + 4;
            if (dataAt + size > block.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                return;
            }

            if (id == 0x0404)
            {
                ReadIim(block.Slice(dataAt, (int)size), b);
                return;
            }

            at = dataAt + (int)((size + 1) & ~1L);
        }
    }

    public static void ReadIim(ReadOnlySpan<byte> data, MetadataBuilder b)
    {
        var utf8 = false;
        string? name = null, headline = null, date = null, time = null;
        var at = 0;
        while (at + 5 <= data.Length && b.Visit())
        {
            if (data[at] != 0x1C)
            {
                b.Note(MediaIssues.MalformedMetadata);
                break;
            }

            var record = data[at + 1];
            var dataset = data[at + 2];
            int length = (data[at + 3] << 8) | data[at + 4];
            if ((length & 0x8000) != 0)
            {
                b.Note(MediaIssues.MalformedMetadata); // extended lengths are not used for these datasets
                break;
            }

            var valueAt = at + 5;
            if (valueAt + length > data.Length)
            {
                b.Note(MediaIssues.TruncatedMetadata);
                break;
            }

            var value = data.Slice(valueAt, length);
            if (record == 1 && dataset == 90)
            {
                utf8 = value.SequenceEqual((ReadOnlySpan<byte>)[0x1B, 0x25, 0x47]);
            }
            else if (record == 2)
            {
                var text = utf8 ? MetadataBuilder.Utf8(value) : MetadataBuilder.Latin1(value);
                switch (dataset)
                {
                    case 25:
                        b.AddKeyword(text);
                        break;
                    case 5:
                        name ??= text;
                        break;
                    case 105:
                        headline ??= text;
                        break;
                    case 55:
                        date ??= text;
                        break;
                    case 60:
                        time ??= text;
                        break;
                }
            }

            at = valueAt + length;
        }

        b.SetTitle(name ?? headline);
        if (date is { Length: 8 } && DateTime.TryParseExact(date + (time is { Length: >= 6 } ? time[..6] : "000000"), "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var taken))
        {
            int? offset = time is { Length: 11 } && time[6] is '+' or '-'
                && int.TryParse(time.AsSpan(7, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                && int.TryParse(time.AsSpan(9, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var m)
                ? (time[6] == '-' ? -1 : 1) * (h * 60 + m)
                : null;
            b.SetTaken(taken, offset, TakenSource.Iptc);
        }
    }
}
