using ArchiveX.Application.Preview;
using ArchiveX.Domain.Media;

namespace ArchiveX.Application.Media;

/// <summary>Where a capture time came from. Values are persisted (<c>MediaInfo.taken_source</c>).</summary>
public enum TakenSource
{
    /// <summary>EXIF DateTimeOriginal (when the shutter was pressed), camera clock.</summary>
    ExifOriginal = 1,

    /// <summary>EXIF DateTimeDigitized, camera clock.</summary>
    ExifDigitized = 2,

    /// <summary>XMP photoshop:DateCreated / xmp:CreateDate.</summary>
    Xmp = 3,

    /// <summary>A video container's creation time (MP4/MOV <c>mvhd</c>): UTC by specification, so the offset is 0.</summary>
    ContainerUtc = 4,

    /// <summary>A QuickTime creation-date tag with its own offset (written by phones).</summary>
    ContainerLocal = 5,

    /// <summary>IPTC-IIM date and time created.</summary>
    Iptc = 6,
}

/// <summary>Things noticed while reading metadata. Values are persisted as a bit mask (<c>MediaInfo.issues</c>).</summary>
[Flags]
public enum MediaIssues
{
    None = 0,

    /// <summary>A metadata block was malformed (bad offsets, impossible counts, loops); the readable rest was kept.</summary>
    MalformedMetadata = 1,

    /// <summary>A metadata block ended before its declared size (truncated file).</summary>
    TruncatedMetadata = 2,

    /// <summary>A limit on metadata size or entry count was reached; the rest was not read.</summary>
    MetadataLimitReached = 4,

    /// <summary>The file name's extension does not fit its content (the content decided).</summary>
    ExtensionMismatch = 8,

    /// <summary>The picture could not be decoded for a fingerprint (the facts were still recorded).</summary>
    NoFingerprint = 16,

    /// <summary>The technical facts of an audio or video stream could not be read (no decoder); tags were still recorded.</summary>
    NoStreamFacts = 32,
}

/// <summary>A position read from a file's GPS metadata. Sensitive: stored only when the user opted in (ADR-094).</summary>
public sealed record GeoPosition(double Latitude, double Longitude, double? AltitudeMeters);

/// <summary>
/// Everything media analysis read from one file (Phase 13, ADR-091). Every value is optional and means "the file declares this
/// and it was readable" — never a default, never derived from the file name. Text values come from inside the file (untrusted)
/// and are clipped to <see cref="MediaLimits.MaxTextLength"/>.
/// </summary>
public sealed record MediaAnalysis
{
    public required MediaAnalysisState State { get; init; }

    public MediaCategory? Category { get; init; }

    /// <summary>Detected content format, lowercase (for example <c>jpeg</c>, <c>isomedia</c>, <c>flac</c>).</summary>
    public string? Format { get; init; }

    /// <summary>Short, path-free explanation of a failure state (shown to the user; part of diagnostics).</summary>
    public string? Detail { get; init; }

    public MediaIssues Issues { get; init; }

    /// <summary>Displayed width (EXIF orientation or video rotation applied).</summary>
    public int? Width { get; init; }

    public int? Height { get; init; }

    /// <summary>EXIF orientation 1–8 as declared.</summary>
    public int? Orientation { get; init; }

    /// <summary>Video rotation in degrees (0, 90, 180, 270) from the track matrix.</summary>
    public int? Rotation { get; init; }

    public int? FrameCount { get; init; }

    public bool? HasAlpha { get; init; }

    /// <summary>Bits per pixel of the stored image (all channels), as the decoder reports it.</summary>
    public int? BitDepth { get; init; }

    /// <summary>Name of an embedded color profile, or "embedded" when one exists without a readable name.</summary>
    public string? ColorProfile { get; init; }

    public TimeSpan? Duration { get; init; }

    public double? FrameRate { get; init; }

    public long? Bitrate { get; init; }

    public int? SampleRate { get; init; }

    public int? Channels { get; init; }

    public string? VideoCodec { get; init; }

    public string? AudioCodec { get; init; }

    /// <summary>Video only: whether an audio track exists (null when unknown).</summary>
    public bool? HasAudio { get; init; }

    /// <summary>Capture time as the device's clock recorded it (<see cref="DateTimeKind.Unspecified"/>; no conversion).</summary>
    public DateTime? TakenLocal { get; init; }

    /// <summary>Offset from UTC the file declares for <see cref="TakenLocal"/>, in minutes; null when the file does not say.</summary>
    public int? TakenOffsetMinutes { get; init; }

    public TakenSource? TakenSource { get; init; }

    public string? CameraMake { get; init; }

    public string? CameraModel { get; init; }

    public string? Lens { get; init; }

    public double? ExposureSeconds { get; init; }

    public double? FNumber { get; init; }

    public int? Iso { get; init; }

    public double? FocalLengthMm { get; init; }

    public int? FocalLength35mm { get; init; }

    /// <summary>Valid coordinates found in the file (stored only with the user's consent; see <see cref="HasLocation"/>).</summary>
    public GeoPosition? Location { get; init; }

    public bool HasLocation => Location is not null;

    public string? Title { get; init; }

    public string? Artist { get; init; }

    public string? Album { get; init; }

    public string? Genre { get; init; }

    public int? Track { get; init; }

    public int? TrackCount { get; init; }

    public int? Year { get; init; }

    /// <summary>Audio: the file embeds a cover picture.</summary>
    public bool? HasCover { get; init; }

    /// <summary>Embedded keywords (IPTC / XMP dc:subject), at most <see cref="MediaLimits.MaxKeywords"/>.</summary>
    public IReadOnlyList<string> Keywords { get; init; } = [];

    /// <summary>Difference hash (64 bits) of the oriented picture; null when no fingerprint was made.</summary>
    public ulong? DifferenceHash { get; init; }

    /// <summary>DCT perceptual hash (64 bits) of the oriented picture; null when no fingerprint was made.</summary>
    public ulong? PerceptualHash { get; init; }

    public static MediaAnalysis Failed(MediaAnalysisState state, string detail, MediaCategory? category = null, string? format = null) =>
        new() { State = state, Detail = detail, Category = category, Format = format };
}

/// <summary>A stored analysis with the identity of the bytes it describes.</summary>
public sealed record MediaRecord(Guid ItemId, MediaAnalysis Analysis, string Stamp, DateTimeOffset AnalyzedUtc)
{
    /// <summary>Group of visually similar pictures (null: none). Members share the value; the value itself means nothing.</summary>
    public long? VisualGroup { get; init; }

    /// <summary>Burst group (same camera, taken seconds apart); null: none.</summary>
    public long? BurstGroup { get; init; }

    /// <summary>A location was found but its coordinates were not stored (storing locations is off).</summary>
    public bool LocationWithheld { get; init; }
}

/// <summary>Compact facts for list and grid rows (duration, dimensions).</summary>
public sealed record MediaBadge(MediaAnalysisState State, int? Width, int? Height, TimeSpan? Duration);

/// <summary>Reads the media facts of one file (Preview layer). Never writes; never starts a program.</summary>
public interface IMediaAnalyzer
{
    /// <summary>
    /// Analyses <paramref name="source"/>. Decoder failures become a failure <see cref="MediaAnalysis.State"/>; I/O errors,
    /// a file that changed while being read and the caller's cancellation are thrown (the job treats them as transient).
    /// </summary>
    Task<MediaAnalysis> AnalyzeAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken);
}

/// <summary>An item media analysis may read, with the stamp of the bytes analysed last time (null: never).</summary>
public sealed record MediaCandidate(Guid ItemId, string Extension, string? Stamp);

/// <summary>What to store for one item.</summary>
public sealed record MediaResult(Guid ItemId, string Stamp, MediaAnalysis Analysis);

public sealed record MediaCounts(long Candidates, long Analyzed, long Unsupported, long Damaged, long OtherFailures, long Fingerprinted,
    long WithLocation, long WithStoredCoordinates, long InVisualGroups, long InBursts)
{
    public long Recorded => Analyzed + Unsupported + Damaged + OtherFailures;
}

/// <summary>Fingerprint and capture facts used to compute groups.</summary>
public sealed record MediaGroupInput(long Row, ulong? PerceptualHash, ulong? DifferenceHash, string? Camera, long? TakenLocalMs);

/// <summary>New group values for one row (null clears).</summary>
public sealed record MediaGroupChange(long Row, long? VisualGroup, long? BurstGroup);

/// <summary>Catalog side of media analysis (Infrastructure). Writes only <c>MediaInfo</c> rows and two library settings.</summary>
public interface IMediaCatalog
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);

    Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Whether GPS coordinates are stored (off by default; only "has a location" is recorded otherwise).</summary>
    Task<bool> StoresLocationsAsync(CancellationToken cancellationToken = default);

    /// <summary>Turning it off removes every stored coordinate in the same call (batched writes).</summary>
    Task SetStoresLocationsAsync(bool store, CancellationToken cancellationToken = default);

    /// <summary>Active image, video and audio items (by extension) with an id after <paramref name="after"/>, in id order.</summary>
    Task<IReadOnlyList<MediaCandidate>> GetCandidatesAsync(Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Stores results in one short transaction. Coordinates are kept only when storing locations is on at save time.</summary>
    Task SaveAsync(IReadOnlyList<MediaResult> results, CancellationToken cancellationToken = default);

    /// <summary>Removes up to <paramref name="limit"/> records after <paramref name="after"/>; null when none was left.</summary>
    Task<Guid?> ClearBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default);

    Task<MediaCounts> CountAsync(CancellationToken cancellationToken = default);

    Task<MediaRecord?> GetAsync(Guid itemId, CancellationToken cancellationToken = default);

    /// <summary>Badges for the rows on screen (at most <see cref="MediaLimits.MaxBadgeItems"/> ids).</summary>
    Task<IReadOnlyDictionary<Guid, MediaBadge>> GetBadgesAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);

    /// <summary>Picture fingerprints and capture facts of analysed images, after row <paramref name="afterRow"/>.</summary>
    Task<IReadOnlyList<MediaGroupInput>> ReadGroupInputsAsync(long afterRow, int limit, CancellationToken cancellationToken = default);

    /// <summary>Current group values of every row that has one (row → (visual, burst)).</summary>
    Task<IReadOnlyDictionary<long, (long? Visual, long? Burst)>> ReadGroupsAsync(CancellationToken cancellationToken = default);

    Task WriteGroupsAsync(IReadOnlyList<MediaGroupChange> changes, CancellationToken cancellationToken = default);
}

public static class MediaLimits
{
    /// <summary>Longest embedded text kept per value (titles, names, keywords): attacker-controlled input.</summary>
    public const int MaxTextLength = 256;

    public const int MaxKeywords = 32;

    /// <summary>At most this many bytes of one metadata block (EXIF, XMP, tag frame, atom) are read.</summary>
    public const int MaxMetadataBlockBytes = 1024 * 1024;

    /// <summary>At most this many entries are visited in one metadata structure (IFD entries, frames, atoms, comments).</summary>
    public const int MaxMetadataEntries = 4096;

    /// <summary>Files larger than this are not decoded for image facts or fingerprints (same as previews).</summary>
    public const long MaxImageFileBytes = 512L * 1024 * 1024;

    /// <summary>Time allowed for one file (decoding and metadata).</summary>
    public static TimeSpan FileTimeout { get; } = TimeSpan.FromSeconds(20);

    public const int MaxBadgeItems = 500;

    /// <summary>Shortens untrusted text without splitting a surrogate pair; control characters are removed; blank → null.</summary>
    public static string? CleanText(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var sb = new System.Text.StringBuilder(Math.Min(value.Length, MaxTextLength));
        foreach (var ch in value)
        {
            if (sb.Length >= MaxTextLength)
            {
                break;
            }

            if (ch == '\0')
            {
                break; // C strings: text ends at the first NUL
            }

            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }

        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
        {
            sb.Length--;
        }

        var text = sb.ToString().Trim();
        return text.Length == 0 ? null : text;
    }
}
