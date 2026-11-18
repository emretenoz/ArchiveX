using System.Text;
using ArchiveX.Application.Media;

namespace ArchiveX.Preview.Media.Metadata;

/// <summary>
/// Collects facts while the metadata readers walk a file. The first reader that sets a value wins (callers run the most
/// authoritative source first: EXIF before XMP before IPTC; container tags before ID3v1). Every text value passes
/// <see cref="MediaLimits.CleanText"/>; every structure walk counts its entries against <see cref="MediaLimits.MaxMetadataEntries"/>.
/// </summary>
internal sealed class MetadataBuilder
{
    private int _entries;

    public MediaIssues Issues { get; private set; }

    public int? Orientation { get; set; }

    public DateTime? Taken { get; private set; }

    public int? TakenOffsetMinutes { get; private set; }

    public TakenSource? TakenSource { get; private set; }

    public string? CameraMake { get; private set; }

    public string? CameraModel { get; private set; }

    public string? Lens { get; private set; }

    public double? ExposureSeconds { get; private set; }

    public double? FNumber { get; private set; }

    public int? Iso { get; private set; }

    public double? FocalLengthMm { get; private set; }

    public int? FocalLength35mm { get; private set; }

    public GeoPosition? Location { get; private set; }

    public string? Title { get; private set; }

    public string? Artist { get; private set; }

    public string? Album { get; private set; }

    public string? Genre { get; private set; }

    public int? Track { get; private set; }

    public int? TrackCount { get; private set; }

    public int? Year { get; private set; }

    public bool? HasCover { get; set; }

    public bool? HasAlpha { get; set; }

    public int? BitDepth { get; set; }

    public string? ColorProfile { get; private set; }

    public int? Rotation { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    public TimeSpan? Duration { get; set; }

    public int? SampleRate { get; set; }

    public int? Channels { get; set; }

    public string? AudioCodec { get; set; }

    public string? VideoCodec { get; set; }

    public bool? HasVideoTrack { get; set; }

    public bool? HasAudioTrack { get; set; }

    public List<string> Keywords { get; } = [];

    public void Note(MediaIssues issue) => Issues |= issue;

    /// <summary>Counts one visited entry; false (and a noted limit) once the budget is spent: the caller stops walking.</summary>
    public bool Visit()
    {
        if (++_entries <= MediaLimits.MaxMetadataEntries)
        {
            return true;
        }

        Note(MediaIssues.MetadataLimitReached);
        return false;
    }

    public void SetTaken(DateTime? local, int? offsetMinutes, TakenSource source)
    {
        if (Taken is null && local is { } value && value.Year is >= 1800 and <= 9999)
        {
            Taken = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
            TakenOffsetMinutes = offsetMinutes is >= -1080 and <= 1080 ? offsetMinutes : null;
            TakenSource = source;
        }
    }

    /// <summary>Adds an offset to a capture time already recorded from the same source (EXIF OffsetTimeOriginal).</summary>
    public void SetTakenOffset(int minutes, TakenSource source)
    {
        if (Taken is not null && TakenSource == source && TakenOffsetMinutes is null && minutes is >= -1080 and <= 1080)
        {
            TakenOffsetMinutes = minutes;
        }
    }

    /// <summary>Adds sub-second precision (EXIF SubSecTimeOriginal) to a capture time from the same source.</summary>
    public void AddSubSeconds(int milliseconds, TakenSource source)
    {
        if (Taken is { } t && TakenSource == source && t.Millisecond == 0 && milliseconds is > 0 and < 1000)
        {
            Taken = t.AddMilliseconds(milliseconds);
        }
    }

    public void SetCamera(string? make, string? model)
    {
        CameraMake ??= MediaLimits.CleanText(make);
        CameraModel ??= MediaLimits.CleanText(model);
    }

    public void SetLens(string? lens) => Lens ??= MediaLimits.CleanText(lens);

    public void SetExposure(double? seconds) => ExposureSeconds ??= seconds is > 0 and < 100_000 ? seconds : null;

    public void SetFNumber(double? value) => FNumber ??= value is > 0 and < 1000 ? Math.Round(value.Value, 2) : null;

    public void SetIso(long? value) => Iso ??= value is > 0 and < 10_000_000 ? (int)value : null;

    public void SetFocalLength(double? mm) => FocalLengthMm ??= mm is > 0 and < 100_000 ? Math.Round(mm.Value, 2) : null;

    public void SetFocalLength35(long? mm) => FocalLength35mm ??= mm is > 0 and < 100_000 ? (int)mm : null;

    /// <summary>Accepts only valid coordinates; exactly (0, 0) is what many devices write without a fix, so it is ignored.</summary>
    public void SetLocation(double latitude, double longitude, double? altitude)
    {
        if (Location is not null || !double.IsFinite(latitude) || !double.IsFinite(longitude)
            || latitude is < -90 or > 90 || longitude is < -180 or > 180 || (latitude == 0 && longitude == 0))
        {
            return;
        }

        Location = new GeoPosition(Math.Round(latitude, 7), Math.Round(longitude, 7),
            altitude is { } a && double.IsFinite(a) && a is > -20_000 and < 100_000 ? Math.Round(a, 2) : null);
    }

    public void SetTitle(string? value) => Title ??= MediaLimits.CleanText(value);

    public void SetArtist(string? value) => Artist ??= MediaLimits.CleanText(value);

    public void SetAlbum(string? value) => Album ??= MediaLimits.CleanText(value);

    public void SetGenre(string? value) => Genre ??= MediaLimits.CleanText(value);

    /// <summary>"3", "3/12" or "03 of 12".</summary>
    public void SetTrack(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var parts = value.Split('/', 2);
        if (Track is null && int.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is > 0 and < 100_000)
        {
            Track = n;
        }

        if (parts.Length == 2)
        {
            SetTrackCount(parts[1]);
        }
    }

    public void SetTrack(int track, int total)
    {
        if (Track is null && track is > 0 and < 100_000)
        {
            Track = track;
        }

        if (TrackCount is null && total is > 0 and < 100_000)
        {
            TrackCount = total;
        }
    }

    public void SetTrackCount(string? value)
    {
        if (TrackCount is null && int.TryParse(value?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is > 0 and < 100_000)
        {
            TrackCount = n;
        }
    }

    /// <summary>The year from a date-like tag ("2019", "2019-05-01", "2019-05-01T10:00").</summary>
    public void SetYear(string? value)
    {
        if (Year is null && value is { Length: >= 4 } && int.TryParse(value.AsSpan(0, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var y)
            && y is >= 1000 and <= 9999 && (value.Length == 4 || !char.IsAsciiDigit(value[4])))
        {
            Year = y;
        }
    }

    public void SetColorProfile(string? name) => ColorProfile ??= MediaLimits.CleanText(name) ?? "embedded";

    public void AddKeyword(string? value)
    {
        if (MediaLimits.CleanText(value) is { } k && Keywords.Count < MediaLimits.MaxKeywords && !Keywords.Contains(k, StringComparer.OrdinalIgnoreCase))
        {
            Keywords.Add(k);
        }
    }

    /// <summary>Decodes tag text that should be UTF-8 or ASCII; invalid sequences become U+FFFD (never an exception).</summary>
    public static string Utf8(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? bytes[..end] : bytes);
    }

    public static string Latin1(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end >= 0 ? bytes[..end] : bytes);
    }
}
