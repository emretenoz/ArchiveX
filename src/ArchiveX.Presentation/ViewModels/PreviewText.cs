using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Preview;

namespace ArchiveX.App.ViewModels;

/// <summary>Localized wording for preview states and facts. Nothing is shown that was not read or recorded.</summary>
internal static class PreviewText
{
    public static string Failure(PreviewFailure failure, ILocalizer l) => l.GetString("PreviewFailure_" + failure);

    public static string Source(SourceStatus status, ILocalizer l) => l.GetString("SourceStatus_" + status);

    public static string Capability(PreviewKind kind, ILocalizer l) => l.GetString("PreviewKind_" + kind);

    public static string FormatName(FileTypeInfo type) => type.Format switch
    {
        ContentFormat.IsoMedia => type.MimeType switch
        {
            "video/quicktime" => "QuickTime (MOV)",
            "audio/mp4" => "MPEG-4 audio",
            _ => "MPEG-4",
        },
        ContentFormat.Matroska => type.MimeType == "video/webm" ? "WebM" : "Matroska",
        ContentFormat.Asf => "Windows Media",
        ContentFormat.SevenZip => "7-Zip",
        ContentFormat.Heif => type.MimeType == "image/avif" ? "AVIF" : "HEIF",
        _ => type.Format.ToString().ToUpperInvariant(),
    };

    /// <summary>Facts in display order. <paramref name="type"/> is null when the file could not be inspected.</summary>
    public static IEnumerable<FactRow> Facts(FileTypeInfo? type, MediaFacts facts, string extension, ILocalizer l)
    {
        var c = CultureInfo.CurrentCulture;
        if (type is { Format: not ContentFormat.Unknown })
        {
            var value = type.Format is ContentFormat.Text or ContentFormat.Empty
                ? l.GetString(type.Format == ContentFormat.Empty ? "Fact_FormatEmpty" : "Fact_FormatText")
                : $"{FormatName(type)} ({type.MimeType})";
            yield return new FactRow(l.GetString("Fact_Format"), value);
            if (type.ExtensionMismatch)
            {
                yield return new FactRow(l.GetString("Fact_Warning"), l.Format("Fact_ExtensionMismatch", extension, FormatName(type)));
            }
        }
        else if (type is not null)
        {
            yield return new FactRow(l.GetString("Fact_Format"), l.GetString("Fact_FormatUnknown"));
        }

        if (facts.Width is { } w && facts.Height is { } h)
        {
            yield return new FactRow(l.GetString("Fact_Dimensions"), string.Format(c, "{0:N0} × {1:N0} px", w, h));
        }

        if (facts.Orientation is { } o && o != 1)
        {
            yield return new FactRow(l.GetString("Fact_Orientation"), l.Format("Fact_OrientationValue", o));
        }

        if (facts.FrameCount is { } frames)
        {
            yield return new FactRow(l.GetString("Fact_Frames"), frames.ToString("N0", c));
        }

        if (facts.PageCount is { } pages)
        {
            yield return new FactRow(l.GetString("Fact_Pages"), pages.ToString("N0", c));
        }

        if (facts.Duration is { } d)
        {
            yield return new FactRow(l.GetString("Fact_Duration"), Duration(d));
        }

        if (facts.FrameRate is { } fps)
        {
            yield return new FactRow(l.GetString("Fact_FrameRate"), string.Format(c, "{0:0.###} fps", fps));
        }

        if (facts.VideoCodec is { } vc)
        {
            yield return new FactRow(l.GetString("Fact_VideoCodec"), vc);
        }

        if (facts.AudioCodec is not null || facts.AudioChannels is not null || facts.SampleRate is not null)
        {
            var parts = new List<string>();
            if (facts.AudioCodec is { } ac)
            {
                parts.Add(ac);
            }

            if (facts.AudioChannels is { } ch)
            {
                parts.Add(l.Format("Fact_Channels", ch));
            }

            if (facts.SampleRate is { } sr)
            {
                parts.Add(string.Format(c, "{0:N0} Hz", sr));
            }

            yield return new FactRow(l.GetString("Fact_Audio"), string.Join(", ", parts));
        }

        if (facts.Bitrate is { } br)
        {
            yield return new FactRow(l.GetString("Fact_Bitrate"), string.Format(c, "{0:N0} kbit/s", br / 1000));
        }

        if (facts.Title is { } title)
        {
            yield return new FactRow(l.GetString("Fact_Title"), title);
        }

        if (facts.Artist is { } artist)
        {
            yield return new FactRow(l.GetString("Fact_Artist"), artist);
        }

        if (facts.Album is { } album)
        {
            yield return new FactRow(l.GetString("Fact_Album"), album);
        }

        if (facts.TextEncoding is { } encoding)
        {
            yield return new FactRow(l.GetString("Fact_Encoding"), encoding);
        }
    }

    public static string Duration(TimeSpan d) =>
        d.TotalHours >= 1
            ? d.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : d.ToString(@"m\:ss", CultureInfo.InvariantCulture) + (d.TotalSeconds < 10 ? d.ToString(@"\.f", CultureInfo.InvariantCulture) : string.Empty);

    public static string Time(DateTimeOffset value) => value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}
