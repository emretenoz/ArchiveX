using System.Globalization;

namespace ArchiveX.Application.Preview;

/// <summary>
/// Facts read from a file's content (dimensions, duration, pages, codecs). Every value is optional: a missing value
/// means it could not be read, never "zero". Nothing here is guessed.
/// </summary>
public sealed record MediaFacts
{
    /// <summary>Pixel width as displayed (EXIF orientation applied).</summary>
    public int? Width { get; init; }

    public int? Height { get; init; }

    /// <summary>EXIF orientation value 1–8 when the image declares one.</summary>
    public int? Orientation { get; init; }

    public int? FrameCount { get; init; }

    public int? PageCount { get; init; }

    public TimeSpan? Duration { get; init; }

    public double? FrameRate { get; init; }

    public int? AudioChannels { get; init; }

    public int? SampleRate { get; init; }

    public long? Bitrate { get; init; }

    public string? VideoCodec { get; init; }

    public string? AudioCodec { get; init; }

    public string? Title { get; init; }

    public string? Artist { get; init; }

    public string? Album { get; init; }

    /// <summary>Text only: encoding the preview used.</summary>
    public string? TextEncoding { get; init; }

    public bool IsEmpty => this == Empty;

    public static MediaFacts Empty { get; } = new();

    // ------------------------------------------------------------------ persistence (Metadata table, media.* keys)

    public const string KeyPrefix = "media.";

    /// <summary>Invariant key/value pairs (keys start with <see cref="KeyPrefix"/>); null values are omitted.</summary>
    public IReadOnlyDictionary<string, string> ToKeyValues()
    {
        var c = CultureInfo.InvariantCulture;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        Add("width", Width?.ToString(c));
        Add("height", Height?.ToString(c));
        Add("orientation", Orientation?.ToString(c));
        Add("frames", FrameCount?.ToString(c));
        Add("pages", PageCount?.ToString(c));
        Add("duration_ms", Duration is { } d ? ((long)d.TotalMilliseconds).ToString(c) : null);
        Add("frame_rate", FrameRate?.ToString("R", c));
        Add("audio_channels", AudioChannels?.ToString(c));
        Add("sample_rate", SampleRate?.ToString(c));
        Add("bitrate", Bitrate?.ToString(c));
        Add("video_codec", VideoCodec);
        Add("audio_codec", AudioCodec);
        Add("title", Title);
        Add("artist", Artist);
        Add("album", Album);
        Add("text_encoding", TextEncoding);
        return values;

        void Add(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                values[KeyPrefix + key] = Clip(value);
            }
        }
    }

    /// <summary>Longest text fact kept (Phase 9): titles and artist names come from tags inside the file.</summary>
    public const int MaxTextLength = 1024;

    /// <summary>Shortens attacker-controlled tag text to <see cref="MaxTextLength"/> without splitting a surrogate pair.</summary>
    public static string Clip(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length <= MaxTextLength)
        {
            return value;
        }

        var end = char.IsHighSurrogate(value[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        return value[..end];
    }

    /// <summary>Reads values written by <see cref="ToKeyValues"/>; unknown keys and unparsable values are ignored.</summary>
    public static MediaFacts FromKeyValues(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var c = CultureInfo.InvariantCulture;
        return new MediaFacts
        {
            Width = Int("width"),
            Height = Int("height"),
            Orientation = Int("orientation"),
            FrameCount = Int("frames"),
            PageCount = Int("pages"),
            Duration = Get("duration_ms") is { } ms && long.TryParse(ms, NumberStyles.Integer, c, out var v) ? TimeSpan.FromMilliseconds(v) : null,
            FrameRate = Get("frame_rate") is { } fr && double.TryParse(fr, NumberStyles.Float, c, out var f) ? f : null,
            AudioChannels = Int("audio_channels"),
            SampleRate = Int("sample_rate"),
            Bitrate = Get("bitrate") is { } b && long.TryParse(b, NumberStyles.Integer, c, out var bv) ? bv : null,
            VideoCodec = Get("video_codec"),
            AudioCodec = Get("audio_codec"),
            Title = Get("title"),
            Artist = Get("artist"),
            Album = Get("album"),
            TextEncoding = Get("text_encoding"),
        };

        string? Get(string key) => values.TryGetValue(KeyPrefix + key, out var value) ? Clip(value) : null;

        int? Int(string key) => Get(key) is { } s && int.TryParse(s, NumberStyles.Integer, c, out var i) ? i : null;
    }
}

/// <summary>Facts recorded in the catalog earlier, with the identity of the bytes they were read from.</summary>
public sealed record RecordedMediaFacts(MediaFacts Facts, string ContentIdentity, DateTimeOffset RecordedUtc);

/// <summary>
/// Stores extracted media facts in the catalog's key/value <c>Metadata</c> table (keys <c>media.*</c>), so they can be
/// shown while a file is offline. Never touches <c>content.text</c> (search content) or any other key.
/// </summary>
public interface IItemMetadataStore
{
    Task<RecordedMediaFacts?> GetMediaFactsAsync(Guid itemId, CancellationToken cancellationToken = default);

    /// <summary>Replaces the item's recorded media facts in one transaction. A missing item is ignored.</summary>
    Task RecordMediaFactsAsync(Guid itemId, MediaFacts facts, string contentIdentity, DateTimeOffset recordedUtc, CancellationToken cancellationToken = default);

    /// <summary>Mark-of-the-Web zone recorded when the item was imported (3 = Internet, 4 = Restricted), or null.</summary>
    Task<int?> GetOriginZoneAsync(Guid itemId, CancellationToken cancellationToken = default);
}
