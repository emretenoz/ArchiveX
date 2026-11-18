using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Media;
using ArchiveX.Domain.Media;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Catalog side of media analysis (Phase 13, ADR-091): one typed <c>MediaInfo</c> row per analysed item plus two library settings.
/// Item rows, user-authored metadata, tags, collections and files are never changed. Coordinates are written only while storing
/// locations is on (checked inside the saving transaction); turning it off removes them.
/// </summary>
public sealed class SqliteMediaCatalog : IMediaCatalog
{
    public const string EnabledKey = "media.analysis.enabled";
    public const string LocationKey = "media.location.store";
    private const int BatchSize = 2000;

    internal static readonly string MediaExtensionList = ItemQuerySql.ExtensionList(
        FileKinds.ExtensionsOf(FileKind.Image).Concat(FileKinds.ExtensionsOf(FileKind.Video)).Concat(FileKinds.ExtensionsOf(FileKind.Audio)));

    private static readonly string[] Columns =
    [
        "item_id", "state", "stamp", "analyzed_utc", "category", "format", "detail", "issues",
        "width", "height", "orientation", "rotation", "frame_count", "has_alpha", "bit_depth", "color_profile",
        "duration_ms", "frame_rate", "bitrate", "sample_rate", "channels", "video_codec", "audio_codec", "has_audio",
        "taken_local", "taken_offset_min", "taken_source", "camera_make", "camera_model", "lens",
        "exposure_s", "f_number", "iso", "focal_mm", "focal_35mm",
        "has_location", "latitude", "longitude", "altitude_m",
        "title", "artist", "album", "genre", "track", "track_count", "year", "has_cover", "keywords",
        "camera_key", "artist_key", "album_key", "genre_key", "codec_key",
        "dhash", "phash", "pband0", "pband1", "pband2", "pband3",
    ];

    private static readonly string UpsertSql =
        $"INSERT INTO MediaInfo ({string.Join(", ", Columns)}) VALUES ({string.Join(", ", Columns.Select(c => "$" + c))}) "
        + "ON CONFLICT (item_id) DO UPDATE SET "
        + string.Join(", ", Columns.Skip(1).Select(c => $"{c} = excluded.{c}"));

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteMediaCatalog(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.Get(c, null, EnabledKey) != "0", cancellationToken);

    public Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => LibrarySettings.Set(c, tx, EnabledKey, enabled ? "1" : "0"), cancellationToken);

    public Task<bool> StoresLocationsAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(c => LibrarySettings.Get(c, null, LocationKey) == "1", cancellationToken);

    public async Task SetStoresLocationsAsync(bool store, CancellationToken cancellationToken = default)
    {
        await _db.WriteAsync((c, tx) => LibrarySettings.Set(c, tx, LocationKey, store ? "1" : "0"), cancellationToken).ConfigureAwait(false);
        if (store)
        {
            return;
        }

        // Remove stored coordinates in short batches so other writers are not held up on a large library.
        while (await _db.WriteAsync(
            (c, tx) => c.Execute(tx, """
                UPDATE MediaInfo SET latitude = NULL, longitude = NULL, altitude_m = NULL
                WHERE rowid IN (SELECT rowid FROM MediaInfo WHERE latitude IS NOT NULL OR longitude IS NOT NULL OR altitude_m IS NOT NULL LIMIT $n)
                """, ("$n", BatchSize)),
            cancellationToken).ConfigureAwait(false) > 0)
        {
        }
    }

    public Task<IReadOnlyList<MediaCandidate>> GetCandidatesAsync(Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.ReadAsync<IReadOnlyList<MediaCandidate>>(
            c =>
            {
                var list = new List<MediaCandidate>(limit);
                using var command = c.Command(null, $"""
                    SELECT i.id, i.extension, m.stamp
                    FROM LibraryItems i INDEXED BY sqlite_autoindex_LibraryItems_1
                    LEFT JOIN MediaInfo m ON m.item_id = i.id
                    WHERE i.id > $after AND +i.trashed_utc IS NULL AND +i.extension IN ({MediaExtensionList})
                    ORDER BY i.id
                    LIMIT $limit
                    """, ("$after", after?.ToDb() ?? string.Empty), ("$limit", limit));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    list.Add(new MediaCandidate(reader.GetString(0).ToGuid(), reader.GetString(1), reader.GetNullableString(2)));
                }

                return list;
            },
            cancellationToken);
    }

    public Task SaveAsync(IReadOnlyList<MediaResult> results, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (results.Count == 0)
        {
            return Task.CompletedTask;
        }

        return _db.WriteAsync(
            (c, tx) =>
            {
                var storeLocations = LibrarySettings.Get(c, tx, LocationKey) == "1";
                foreach (var r in results)
                {
                    if (!ItemRows.ItemExists(c, tx, r.ItemId))
                    {
                        continue; // removed meanwhile
                    }

                    c.Execute(tx, UpsertSql, Values(r, storeLocations, _clock.UtcNow));
                }
            },
            cancellationToken);
    }

    public Task<Guid?> ClearBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.WriteAsync<Guid?>(
            (c, tx) =>
            {
                var ids = new List<string>(limit);
                using (var command = c.Command(tx, "SELECT item_id FROM MediaInfo WHERE item_id > $after ORDER BY item_id LIMIT $limit",
                    ("$after", after?.ToDb() ?? string.Empty), ("$limit", limit)))
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        ids.Add(reader.GetString(0));
                    }
                }

                foreach (var id in ids)
                {
                    c.Execute(tx, "DELETE FROM MediaInfo WHERE item_id = $id", ("$id", id));
                }

                return ids.Count == 0 ? null : ids[^1].ToGuid();
            },
            cancellationToken);
    }

    public Task<MediaCounts> CountAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var candidates = c.Scalar<long>(null, $"SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NULL AND extension IN ({MediaExtensionList})");
                using var command = c.Command(null, """
                    SELECT
                        coalesce(sum(state = 0), 0), coalesce(sum(state = 1), 0), coalesce(sum(state = 2), 0), coalesce(sum(state > 2), 0),
                        coalesce(sum(phash IS NOT NULL), 0), coalesce(sum(has_location = 1), 0), coalesce(sum(latitude IS NOT NULL), 0),
                        coalesce(sum(visual_group IS NOT NULL), 0), coalesce(sum(burst_group IS NOT NULL), 0)
                    FROM MediaInfo m JOIN LibraryItems i ON i.id = m.item_id AND i.trashed_utc IS NULL
                    """);
                using var r = command.ExecuteReader();
                r.Read();
                return new MediaCounts(candidates, r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
                    r.GetInt64(6), r.GetInt64(7), r.GetInt64(8));
            },
            cancellationToken);

    public Task<MediaRecord?> GetAsync(Guid itemId, CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                using var command = c.Command(null, $"SELECT {string.Join(", ", Columns)}, visual_group, burst_group FROM MediaInfo WHERE item_id = $id",
                    ("$id", itemId.ToDb()));
                using var r = command.ExecuteReader();
                return r.Read() ? Read(r) : null;
            },
            cancellationToken);

    public Task<IReadOnlyDictionary<Guid, MediaBadge>> GetBadgesAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count > MediaLimits.MaxBadgeItems)
        {
            throw new ArgumentException($"At most {MediaLimits.MaxBadgeItems} items per call.", nameof(itemIds));
        }

        return _db.ReadAsync<IReadOnlyDictionary<Guid, MediaBadge>>(
            c =>
            {
                var result = new Dictionary<Guid, MediaBadge>();
                if (itemIds.Count == 0)
                {
                    return result;
                }

                var json = "[" + string.Join(",", itemIds.Select(id => "\"" + id.ToDb() + "\"")) + "]";
                using var command = c.Command(null,
                    "SELECT item_id, state, width, height, duration_ms FROM MediaInfo WHERE item_id IN (SELECT value FROM json_each($ids))", ("$ids", json));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    result[r.GetString(0).ToGuid()] = new MediaBadge((MediaAnalysisState)r.GetInt64(1), Int(r, 2), Int(r, 3),
                        r.GetNullableInt64(4) is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
                }

                return result;
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<MediaGroupInput>> ReadGroupInputsAsync(long afterRow, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.ReadAsync<IReadOnlyList<MediaGroupInput>>(
            c =>
            {
                var list = new List<MediaGroupInput>(limit);
                using var command = c.Command(null, """
                    SELECT m.rowid, m.phash, m.dhash, m.camera_key, m.taken_local
                    FROM MediaInfo m JOIN LibraryItems i ON i.id = m.item_id AND i.trashed_utc IS NULL
                    WHERE m.rowid > $after AND m.state = 0 AND m.category = 1 AND (m.phash IS NOT NULL OR (m.camera_key IS NOT NULL AND m.taken_local IS NOT NULL))
                    ORDER BY m.rowid LIMIT $limit
                    """, ("$after", afterRow), ("$limit", limit));
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    list.Add(new MediaGroupInput(r.GetInt64(0),
                        r.GetNullableInt64(1) is { } p ? PerceptualHash.FromStored(p) : null,
                        r.GetNullableInt64(2) is { } d ? PerceptualHash.FromStored(d) : null,
                        r.GetNullableString(3), r.GetNullableInt64(4)));
                }

                return list;
            },
            cancellationToken);
    }

    public Task<IReadOnlyDictionary<long, (long? Visual, long? Burst)>> ReadGroupsAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync<IReadOnlyDictionary<long, (long? Visual, long? Burst)>>(
            c =>
            {
                var map = new Dictionary<long, (long?, long?)>();
                using var command = c.Command(null, "SELECT rowid, visual_group, burst_group FROM MediaInfo WHERE visual_group IS NOT NULL OR burst_group IS NOT NULL");
                using var r = command.ExecuteReader();
                while (r.Read())
                {
                    map[r.GetInt64(0)] = (r.GetNullableInt64(1), r.GetNullableInt64(2));
                }

                return map;
            },
            cancellationToken);

    public async Task WriteGroupsAsync(IReadOnlyList<MediaGroupChange> changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        for (var start = 0; start < changes.Count; start += BatchSize)
        {
            var batch = changes.Skip(start).Take(BatchSize).ToArray();
            await _db.WriteAsync(
                (c, tx) =>
                {
                    foreach (var change in batch)
                    {
                        c.Execute(tx, "UPDATE MediaInfo SET visual_group = $v, burst_group = $b WHERE rowid = $r",
                            ("$v", change.VisualGroup), ("$b", change.BurstGroup), ("$r", change.Row));
                    }
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ mapping

    private static (string, object?)[] Values(MediaResult result, bool storeLocations, DateTimeOffset now)
    {
        var a = result.Analysis;
        var p = a.PerceptualHash;
        var location = storeLocations ? a.Location : null;
        object?[] values =
        [
            result.ItemId.ToDb(), (long)a.State, result.Stamp, now.ToDb(), a.Category is { } cat ? (long)cat : null,
            a.Format, Clip(a.Detail), (long)a.Issues,
            Positive(a.Width), Positive(a.Height), a.Orientation is >= 1 and <= 8 ? a.Orientation : null,
            a.Rotation is 0 or 90 or 180 or 270 ? a.Rotation : null, Positive(a.FrameCount), Bool(a.HasAlpha), Positive(a.BitDepth), Clip(a.ColorProfile),
            a.Duration is { } d && d >= TimeSpan.Zero ? (long)d.TotalMilliseconds : null, PositiveReal(a.FrameRate), a.Bitrate is > 0 ? a.Bitrate : null,
            Positive(a.SampleRate), Positive(a.Channels), Clip(a.VideoCodec), Clip(a.AudioCodec), Bool(a.HasAudio),
            a.TakenLocal is { } t ? WallClockMs(t) : null, a.TakenLocal is not null && a.TakenOffsetMinutes is >= -1080 and <= 1080 ? a.TakenOffsetMinutes : null,
            a.TakenLocal is not null && a.TakenSource is { } ts ? (long)ts : null,
            Clip(a.CameraMake), Clip(a.CameraModel), Clip(a.Lens),
            PositiveReal(a.ExposureSeconds), PositiveReal(a.FNumber), Positive(a.Iso), PositiveReal(a.FocalLengthMm), Positive(a.FocalLength35mm),
            a.HasLocation ? 1L : 0L, location?.Latitude, location?.Longitude, location?.AltitudeMeters,
            Clip(a.Title), Clip(a.Artist), Clip(a.Album), Clip(a.Genre), Positive(a.Track), Positive(a.TrackCount),
            a.Year is >= 1 and <= 9999 ? a.Year : null, Bool(a.HasCover),
            a.Keywords.Count == 0 ? null : string.Join("; ", a.Keywords.Take(MediaLimits.MaxKeywords).Select(k => Clip(k))),
            Key(Join(a.CameraMake, a.CameraModel)), Key(a.Artist), Key(a.Album), Key(a.Genre), Key(Join(a.VideoCodec, a.AudioCodec)),
            a.DifferenceHash is { } dh ? PerceptualHash.ToStored(dh) : null, p is { } ph ? PerceptualHash.ToStored(ph) : null,
            p is { } b0 ? (long)PerceptualHash.Band(b0, 0) : null, p is { } b1 ? (long)PerceptualHash.Band(b1, 1) : null,
            p is { } b2 ? (long)PerceptualHash.Band(b2, 2) : null, p is { } b3 ? (long)PerceptualHash.Band(b3, 3) : null,
        ];
        var parameters = new (string, object?)[Columns.Length];
        for (var i = 0; i < Columns.Length; i++)
        {
            parameters[i] = ("$" + Columns[i], values[i]);
        }

        return parameters;
    }

    private static MediaRecord Read(SqliteDataReader r)
    {
        int Ord(string name) => Array.IndexOf(Columns, name);
        string? S(string name) => r.GetNullableString(Ord(name));
        int? I(string name) => Int(r, Ord(name));
        double? D(string name) => r.IsDBNull(Ord(name)) ? null : r.GetDouble(Ord(name));
        bool? B(string name) => r.IsDBNull(Ord(name)) ? null : r.GetInt64(Ord(name)) == 1;
        long? L(string name) => r.GetNullableInt64(Ord(name));

        var hasLocation = r.GetInt64(Ord("has_location")) == 1;
        GeoPosition? location = hasLocation && D("latitude") is { } lat && D("longitude") is { } lon ? new GeoPosition(lat, lon, D("altitude_m")) : null;
        var analysis = new MediaAnalysis
        {
            State = (MediaAnalysisState)r.GetInt64(Ord("state")),
            Category = L("category") is { } cat ? (MediaCategory)cat : null,
            Format = S("format"),
            Detail = S("detail"),
            Issues = (MediaIssues)r.GetInt64(Ord("issues")),
            Width = I("width"),
            Height = I("height"),
            Orientation = I("orientation"),
            Rotation = I("rotation"),
            FrameCount = I("frame_count"),
            HasAlpha = B("has_alpha"),
            BitDepth = I("bit_depth"),
            ColorProfile = S("color_profile"),
            Duration = L("duration_ms") is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            FrameRate = D("frame_rate"),
            Bitrate = L("bitrate"),
            SampleRate = I("sample_rate"),
            Channels = I("channels"),
            VideoCodec = S("video_codec"),
            AudioCodec = S("audio_codec"),
            HasAudio = B("has_audio"),
            TakenLocal = L("taken_local") is { } taken ? DateTime.SpecifyKind(DateTimeOffset.FromUnixTimeMilliseconds(taken).UtcDateTime, DateTimeKind.Unspecified) : null,
            TakenOffsetMinutes = I("taken_offset_min"),
            TakenSource = L("taken_source") is { } src ? (TakenSource)src : null,
            CameraMake = S("camera_make"),
            CameraModel = S("camera_model"),
            Lens = S("lens"),
            ExposureSeconds = D("exposure_s"),
            FNumber = D("f_number"),
            Iso = I("iso"),
            FocalLengthMm = D("focal_mm"),
            FocalLength35mm = I("focal_35mm"),
            Location = location,
            Title = S("title"),
            Artist = S("artist"),
            Album = S("album"),
            Genre = S("genre"),
            Track = I("track"),
            TrackCount = I("track_count"),
            Year = I("year"),
            HasCover = B("has_cover"),
            Keywords = S("keywords") is { } k ? k.Split("; ", StringSplitOptions.RemoveEmptyEntries) : [],
            DifferenceHash = L("dhash") is { } dh ? PerceptualHash.FromStored(dh) : null,
            PerceptualHash = L("phash") is { } ph ? PerceptualHash.FromStored(ph) : null,
        };
        return new MediaRecord(S("item_id")!.ToGuid(), analysis, S("stamp")!, r.GetInt64(Ord("analyzed_utc")).ToTime())
        {
            VisualGroup = r.GetNullableInt64(Columns.Length),
            BurstGroup = r.GetNullableInt64(Columns.Length + 1),
            LocationWithheld = hasLocation && location is null,
        };
    }

    /// <summary>A camera-clock time as milliseconds of that wall-clock value counted as UTC (no zone conversion).</summary>
    internal static long WallClockMs(DateTime wallClock) =>
        new DateTimeOffset(DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified), TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>
    /// Text that "contains" conditions compare with, folded like all search text: Turkish ı/İ as i/I, diacritics removed (as the
    /// full-text tokenizer does: "dönence" finds "Dönence"), upper-invariant. Used for stored keys and search needles alike.
    /// </summary>
    internal static string? Key(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var decomposed = SearchText.Normalize(text).Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
    }

    private static string? Join(string? a, string? b) =>
        (a, b) switch
        {
            (null, null) => null,
            (_, null) => a,
            (null, _) => b,
            _ => a + " " + b,
        };

    private static string? Clip(string? text) => MediaLimits.CleanText(text);

    private static int? Positive(int? value) => value is > 0 ? value : null;

    private static double? PositiveReal(double? value) => value is > 0 and < double.MaxValue && double.IsFinite(value.Value) ? value : null;

    private static long? Bool(bool? value) => value is { } b ? (b ? 1 : 0) : null;

    private static int? Int(SqliteDataReader r, int ordinal) =>
        r.IsDBNull(ordinal) ? null : (int)Math.Clamp(r.GetInt64(ordinal), int.MinValue, int.MaxValue);

}
