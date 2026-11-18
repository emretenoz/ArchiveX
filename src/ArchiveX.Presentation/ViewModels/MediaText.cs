using System.Globalization;
using ArchiveX.App.Services;
using ArchiveX.Application.Media;
using ArchiveX.Domain.Media;

namespace ArchiveX.App.ViewModels;

/// <summary>
/// Display rows for a stored media analysis (Phase 13). Only values the file declared are shown; missing values produce no row,
/// never a placeholder. Capture times are shown as the device recorded them, with the offset when the file states one. Coordinates
/// appear only when the user chose to store them; otherwise the pane says a location exists but was not stored.
/// </summary>
public static class MediaText
{
    public static IEnumerable<FactRow> Rows(MediaRecord record, bool currentBytes, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(l);
        var a = record.Analysis;
        var c = CultureInfo.CurrentCulture;
        var state = l.GetString("MediaState_" + a.State);
        if (a.Detail is { } detail && a.State != MediaAnalysisState.Analyzed)
        {
            state += " — " + Detail(detail, l);
        }

        yield return new FactRow(l.GetString("Media_Analysis"), state);
        yield return new FactRow(l.GetString("Media_AnalyzedOn"),
            l.Format(currentBytes ? "Media_AnalyzedCurrent" : "Media_AnalyzedEarlier", PreviewText.Time(record.AnalyzedUtc)));

        if (a.TakenLocal is { } taken)
        {
            var when = taken.ToString(taken.Millisecond == 0 ? "G" : "yyyy-MM-dd HH:mm:ss.fff", c);
            var zone = a.TakenOffsetMinutes is { } offset
                ? l.Format("Media_TakenOffset", (offset < 0 ? "-" : "+") + TimeSpan.FromMinutes(Math.Abs(offset)).ToString(@"hh\:mm", c))
                : l.GetString("Media_TakenNoZone");
            yield return new FactRow(l.GetString("Media_Taken"), when + " " + zone + (a.TakenSource is { } s ? " · " + l.GetString("TakenSource_" + s) : string.Empty));
        }

        if (Join(" ", a.CameraMake, a.CameraModel) is { } camera)
        {
            yield return new FactRow(l.GetString("Media_Camera"), camera);
        }

        if (a.Lens is { } lens)
        {
            yield return new FactRow(l.GetString("Media_Lens"), lens);
        }

        var exposure = Join(" · ",
            a.ExposureSeconds is { } e ? (e >= 1 ? e.ToString("0.#", c) + " s" : "1/" + Math.Round(1 / e).ToString(c) + " s") : null,
            a.FNumber is { } f ? "f/" + f.ToString("0.#", c) : null,
            a.Iso is { } iso ? "ISO " + iso.ToString(c) : null,
            a.FocalLengthMm is { } mm ? mm.ToString("0.#", c) + " mm" + (a.FocalLength35mm is { } eq ? " " + l.Format("Media_Equivalent", eq.ToString(c)) : string.Empty) : null);
        if (exposure is not null)
        {
            yield return new FactRow(l.GetString("Media_Exposure"), exposure);
        }

        if (a.HasLocation || record.LocationWithheld)
        {
            yield return new FactRow(l.GetString("Media_Location"), a.Location is { } p
                ? p.Latitude.ToString("0.00000", CultureInfo.InvariantCulture) + ", " + p.Longitude.ToString("0.00000", CultureInfo.InvariantCulture)
                    + (p.AltitudeMeters is { } alt ? " · " + alt.ToString("0", c) + " m" : string.Empty)
                : l.GetString("Media_LocationWithheld"));
        }

        if (a.Rotation is { } rotation and not 0)
        {
            yield return new FactRow(l.GetString("Media_Rotation"), rotation.ToString(c) + "°");
        }

        if (a.HasAudio is { } hasAudio)
        {
            yield return new FactRow(l.GetString("Media_AudioTrack"), l.GetString(hasAudio ? "Common_Yes" : "Common_No"));
        }

        var picture = Join(" · ",
            a.BitDepth is { } bits ? l.Format("Media_Bits", bits.ToString(c)) : null,
            a.HasAlpha == true ? l.GetString("Media_Transparency") : null,
            a.ColorProfile is { } profile ? l.Format("Media_Profile", profile) : null);
        if (picture is not null)
        {
            yield return new FactRow(l.GetString("Media_Picture"), picture);
        }

        if (a.Genre is { } genre)
        {
            yield return new FactRow(l.GetString("Media_Genre"), genre);
        }

        if (a.Track is { } track)
        {
            yield return new FactRow(l.GetString("Media_Track"), a.TrackCount is { } total ? track.ToString(c) + " / " + total.ToString(c) : track.ToString(c));
        }

        if (a.Year is { } year)
        {
            yield return new FactRow(l.GetString("Media_Year"), year.ToString(c));
        }

        if (a.HasCover is { } cover)
        {
            yield return new FactRow(l.GetString("Media_Cover"), l.GetString(cover ? "Common_Yes" : "Common_No"));
        }

        if (a.Keywords.Count > 0)
        {
            yield return new FactRow(l.GetString("Media_Keywords"), string.Join(", ", a.Keywords));
        }

        if (a.Category == MediaCategory.Image && a.State == MediaAnalysisState.Analyzed)
        {
            var fingerprint = a.PerceptualHash is null ? l.GetString("Media_NoFingerprint") : l.GetString("Media_Fingerprint");
            if (record.VisualGroup is not null)
            {
                fingerprint += " · " + l.GetString("Media_InVisualGroup");
            }

            if (record.BurstGroup is not null)
            {
                fingerprint += " · " + l.GetString("Media_InBurst");
            }

            yield return new FactRow(l.GetString("Media_Similarity"), fingerprint);
        }

        var notes = Enum.GetValues<MediaIssues>().Where(i => i != MediaIssues.None && a.Issues.HasFlag(i)).Select(i => l.GetString("MediaIssue_" + i)).ToArray();
        if (notes.Length > 0)
        {
            yield return new FactRow(l.GetString("Fact_Warning"), string.Join(" ", notes));
        }
    }

    /// <summary>The localized explanation of a failure code stored in the record ("no-decoder", "pixels-over-limit" …).</summary>
    public static string Detail(string code, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(l);
        var text = l.GetString("MediaDetail_" + (code ?? string.Empty).Replace('-', '_'));
        return text.StartsWith('[') && text.EndsWith(']') ? code ?? string.Empty : text;
    }

    private static string? Join(string separator, params string?[] parts)
    {
        var present = parts.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        return present.Length == 0 ? null : string.Join(separator, present);
    }
}
