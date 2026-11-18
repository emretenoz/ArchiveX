using ArchiveX.Application.Catalog;
using ArchiveX.Application.Media;
using ArchiveX.Application.Search;
using ArchiveX.Domain.Media;
using ArchiveX.Domain.Search;
using ArchiveX.Tests.Support;

namespace ArchiveX.Infrastructure.Tests.Catalog;

/// <summary>Phase 13 catalog side of media analysis: typed storage, privacy of coordinates, badges, clearing, search over MediaInfo.</summary>
public class MediaCatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MediaAnalysis Photo(int width, int height, string? camera = null, DateTime? taken = null, ulong? phash = null, GeoPosition? location = null) => new()
    {
        State = MediaAnalysisState.Analyzed,
        Category = MediaCategory.Image,
        Format = "jpeg",
        Width = width,
        Height = height,
        CameraMake = camera,
        CameraModel = camera is null ? null : "Model",
        TakenLocal = taken,
        TakenSource = taken is null ? null : TakenSource.ExifOriginal,
        PerceptualHash = phash,
        DifferenceHash = phash,
        Location = location,
    };

    private static async Task<string[]> Find(TestLibrary lib, string text)
    {
        var page = await lib.Catalog.QueryItemsAsync(new ItemQuery { Where = SearchSyntax.Parse(text, TimeZoneInfo.Utc).Expression, PageSize = 100 }, Ct);
        return page.Items.Select(i => i.DisplayName).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task Every_fact_is_stored_typed_and_read_back()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("klip.mp4");
        var media = lib.Get<IMediaCatalog>();
        var analysis = new MediaAnalysis
        {
            State = MediaAnalysisState.Analyzed,
            Category = MediaCategory.Video,
            Format = "isomedia",
            Issues = MediaIssues.MalformedMetadata | MediaIssues.ExtensionMismatch,
            Width = 1080, Height = 1920, Rotation = 90, Duration = TimeSpan.FromMilliseconds(90_500), FrameRate = 29.97, Bitrate = 8_000_000,
            SampleRate = 48_000, Channels = 2, VideoCodec = "H264", AudioCodec = "AAC", HasAudio = true,
            TakenLocal = new DateTime(2022, 7, 15, 10, 30, 0, 250), TakenOffsetMinutes = 120, TakenSource = TakenSource.ContainerLocal,
            CameraMake = "Phone Maker", CameraModel = "Phone 1", Lens = "Main", ExposureSeconds = 0.004, FNumber = 1.8, Iso = 100,
            FocalLengthMm = 4.2, FocalLength35mm = 26, Title = "Tatil", Artist = "Ben", Album = "Yaz", Genre = "Ev videosu", Track = 1,
            TrackCount = 3, Year = 2022, HasCover = false, Keywords = ["deniz", "kum"], DifferenceHash = ulong.MaxValue, PerceptualHash = 0x8000_0000_0000_0001UL,
            Location = new GeoPosition(40.7128, -74.006, 10),
        };

        await media.SetStoresLocationsAsync(true, Ct);
        await media.SaveAsync([new MediaResult(item.Id, "m1|stamp", analysis)], Ct);
        var record = await media.GetAsync(item.Id, Ct);

        Assert.NotNull(record);
        Assert.Equal("m1|stamp", record.Stamp);
        Assert.Equal(lib.Clock.UtcNow, record.AnalyzedUtc);
        Assert.Equivalent(analysis with { Keywords = [] }, record.Analysis with { Keywords = [] });
        Assert.Equal(["deniz", "kum"], record.Analysis.Keywords);
        Assert.Equal(DateTimeKind.Unspecified, record.Analysis.TakenLocal!.Value.Kind);
        Assert.False(record.LocationWithheld);
    }

    [Fact]
    public async Task Coordinates_are_withheld_unless_storing_locations_is_on()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.jpg");
        var media = lib.Get<IMediaCatalog>();

        await media.SaveAsync([new MediaResult(item.Id, "s", Photo(10, 10, location: new GeoPosition(1.5, 2.5, null)))], Ct);
        var record = await media.GetAsync(item.Id, Ct);

        Assert.True(record!.LocationWithheld);
        Assert.Null(record.Analysis.Location);
        Assert.Equal(["a.jpg"], await Find(lib, "location:yes"));
        Assert.Equal(1, (await media.CountAsync(Ct)).WithLocation);
        Assert.Equal(0, (await media.CountAsync(Ct)).WithStoredCoordinates);
    }

    [Fact]
    public async Task Hostile_values_are_clipped_or_dropped_before_storage()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.jpg");
        var media = lib.Get<IMediaCatalog>();
        var bad = Photo(-5, 0) with { Title = new string('x', 5000), Orientation = 99, Rotation = 45, FrameRate = double.NaN, Year = 0, Keywords = Enumerable.Range(0, 100).Select(i => "k" + i).ToArray() };

        await media.SaveAsync([new MediaResult(item.Id, "s", bad)], Ct);
        var a = (await media.GetAsync(item.Id, Ct))!.Analysis;

        Assert.Null(a.Width);
        Assert.Null(a.Height);
        Assert.Null(a.Orientation);
        Assert.Null(a.Rotation);
        Assert.Null(a.FrameRate);
        Assert.Null(a.Year);
        Assert.Equal(MediaLimits.MaxTextLength, a.Title!.Length);
        Assert.Equal(MediaLimits.MaxKeywords, a.Keywords.Count);
    }

    [Fact]
    public async Task Search_conditions_use_the_media_records()
    {
        using var lib = await TestLibrary.CreateAsync();
        var media = lib.Get<IMediaCatalog>();
        var wide = await lib.AddReferencedAsync("genis.jpg");
        var tall = await lib.AddReferencedAsync("uzun.jpg");
        var song = await lib.AddReferencedAsync("sarki.mp3");
        var bad = await lib.AddReferencedAsync("bozuk.jpg");
        await lib.AddReferencedAsync("bekleyen.png");
        await lib.AddReferencedAsync("belge.pdf");
        await media.SaveAsync(
        [
            new MediaResult(wide.Id, "s", Photo(4000, 3000, "İstanbul Kamera", new DateTime(2024, 5, 1, 23, 30, 0))),
            new MediaResult(tall.Id, "s", Photo(1000, 2000, null, new DateTime(2024, 5, 2, 0, 30, 0))),
            new MediaResult(song.Id, "s", new MediaAnalysis
            {
                State = MediaAnalysisState.Analyzed, Category = MediaCategory.Audio, Duration = TimeSpan.FromMinutes(4), Artist = "Barış Manço",
                Album = "Dönence", Genre = "Rock", AudioCodec = "MP3",
            }),
            new MediaResult(bad.Id, "s", MediaAnalysis.Failed(MediaAnalysisState.Damaged, "not-decodable", MediaCategory.Image, "jpeg")),
        ], Ct);

        Assert.Equal(["genis.jpg"], await Find(lib, "width>3000"));
        Assert.Equal(["genis.jpg", "uzun.jpg"], await Find(lib, "height:2000 OR orientation:landscape"));
        Assert.Equal(["uzun.jpg"], await Find(lib, "orientation:portrait"));
        Assert.Equal(["genis.jpg"], await Find(lib, "taken:2024-05-01")); // 23:30 camera clock is still the 1st
        Assert.Equal(["uzun.jpg"], await Find(lib, "taken:2024-05-02"));
        Assert.Equal(["genis.jpg"], await Find(lib, "camera:\"istanbul\"")); // ASCII search, but İ is upper-invariant I
        Assert.Equal(["sarki.mp3"], await Find(lib, "artist:barış duration:3m..5m"));
        Assert.Equal(["sarki.mp3"], await Find(lib, "album:DÖNENCE genre:rock codec:mp3"));
        Assert.Equal(["bozuk.jpg"], await Find(lib, "media:damaged"));
        Assert.Equal(["bekleyen.png"], await Find(lib, "media:pending")); // the PDF is not a media type
        Assert.Equal(["bozuk.jpg", "genis.jpg", "sarki.mp3", "uzun.jpg"], await Find(lib, "media:analyzed OR media:damaged"));
        Assert.Equal(["bekleyen.png", "belge.pdf", "bozuk.jpg", "sarki.mp3", "uzun.jpg"], await Find(lib, "-width>3000"));
    }

    [Fact]
    public async Task Small_set_and_per_row_probe_forms_return_the_same_items()
    {
        // The catalog picks the form by an index-bounded count (≤ 50,000 → id set / driver, otherwise a per-row probe). Small test
        // libraries always take the first form; compiling without database facts forces the probe form. Both must agree.
        using var lib = await TestLibrary.CreateAsync();
        var media = lib.Get<IMediaCatalog>();
        var rng = new Random(5);
        for (var i = 0; i < 60; i++)
        {
            var item = await lib.AddReferencedAsync($"m{i:00}.{(i % 3 == 0 ? "mp3" : "jpg")}");
            if (i % 7 == 6)
            {
                continue; // pending
            }

            await media.SaveAsync([new MediaResult(item.Id, "s", i % 3 == 0
                ? new MediaAnalysis { State = MediaAnalysisState.Analyzed, Category = MediaCategory.Audio, Duration = TimeSpan.FromSeconds(rng.Next(30, 400)), Artist = "Sanatçı " + (i % 4) }
                : Photo(rng.Next(100, 5000), rng.Next(100, 5000), "Cam " + (i % 5), new DateTime(2024, 1 + i % 12, 1 + i % 27), (ulong)rng.NextInt64()))], Ct);
        }

        foreach (var text in new[] { "width>=2000", "orientation:portrait -camera:\"cam 1\"", "taken:2024-03..2024-07 OR duration>2m", "artist:sanatci media:analyzed", "media:pending", "-media:pending type:image", "similar:no burst:no" })
        {
            var q = new ItemQuery { Where = SearchSyntax.Parse(text, TimeZoneInfo.Utc).Expression, PageSize = 500 };
            var expected = (await lib.Catalog.QueryItemsAsync(q, Ct)).Items.Select(i => i.Id).Order().ToArray();
            var (pageSql, pageParams, _, _) = ArchiveX.Infrastructure.Catalog.SqliteLibraryCatalog.BuildPageSql(q, lib.Clock.UtcNow);
            var (countSql, countParams) = ArchiveX.Infrastructure.Catalog.SqliteLibraryCatalog.BuildCountSql(q, lib.Clock.UtcNow);
            Assert.Contains("EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = i.id", pageSql + text, StringComparison.Ordinal);
            using var c = lib.Connections.Open();
            var probed = new List<Guid>();
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = pageSql;
                foreach (var (n, v) in pageParams)
                {
                    cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
                }

                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    probed.Add(Guid.Parse(r.GetString(r.GetOrdinal("id"))));
                }
            }

            Assert.True(expected.SequenceEqual(probed.Order()), text);
            Assert.Equal(expected.Length, await lib.Catalog.CountItemsAsync(q, Ct));
            using var count = c.CreateCommand();
            count.CommandText = countSql;
            foreach (var (n, v) in countParams)
            {
                count.Parameters.AddWithValue(n, v ?? DBNull.Value);
            }

            Assert.Equal((long)expected.Length, (long)count.ExecuteScalar()!);
        }
    }

    [Fact]
    public async Task Width_and_capture_conditions_are_answered_from_their_indexes()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        foreach (var (sql, index) in new[]
        {
            ("SELECT item_id FROM MediaInfo m WHERE m.width >= 1000", "IX_MediaInfo_Width"),
            ("SELECT item_id FROM MediaInfo m WHERE m.taken_local >= 0", "IX_MediaInfo_Taken"),
            ("SELECT item_id FROM MediaInfo m WHERE m.duration_ms < 5", "IX_MediaInfo_Duration"),
        })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var r = cmd.ExecuteReader();
            var plan = string.Empty;
            while (r.Read())
            {
                plan += r.GetString(3) + "\n";
            }

            Assert.Contains(index, plan, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Badges_and_clearing_work_in_batches()
    {
        using var lib = await TestLibrary.CreateAsync();
        var media = lib.Get<IMediaCatalog>();
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            var item = await lib.AddReferencedAsync($"v{i}.mp4");
            ids.Add(item.Id);
            await media.SaveAsync([new MediaResult(item.Id, "s", new MediaAnalysis { State = MediaAnalysisState.Analyzed, Width = 640, Height = 360, Duration = TimeSpan.FromSeconds(i) })], Ct);
        }

        var badges = await media.GetBadgesAsync(ids.Take(5).ToArray(), Ct);
        Assert.Equal(5, badges.Count);
        Assert.Equal(TimeSpan.FromSeconds(3), badges[ids[3]].Duration);
        await Assert.ThrowsAsync<ArgumentException>(() => media.GetBadgesAsync(Enumerable.Range(0, MediaLimits.MaxBadgeItems + 1).Select(_ => Guid.NewGuid()).ToArray(), Ct));

        Guid? after = null;
        var batches = 0;
        while (await media.ClearBatchAsync(after, 5, Ct) is { } last)
        {
            after = last;
            batches++;
        }

        Assert.Equal(3, batches);
        Assert.Equal(0, (await media.CountAsync(Ct)).Recorded);
        Assert.Equal(12, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct)); // items are never removed
    }

    [Fact]
    public async Task Visual_and_burst_neighbours_come_from_the_records_without_opening_files()
    {
        using var lib = await TestLibrary.CreateAsync();
        var media = lib.Get<IMediaCatalog>();
        var a = await lib.AddReferencedAsync("a.jpg", size: 1000);
        var b = await lib.AddReferencedAsync("b.jpg", size: 9_000_000);
        var c = await lib.AddReferencedAsync("c.jpg", size: 50);
        const ulong hash = 0x0F0F_F0F0_1234_ABCDUL;
        await media.SaveAsync(
        [
            new MediaResult(a.Id, "s", Photo(10, 10, phash: hash)),
            new MediaResult(b.Id, "s", Photo(10, 10, phash: hash ^ 0b1_0000_0001)),
            new MediaResult(c.Id, "s", Photo(10, 10, phash: ~hash)),
        ], Ct);

        var found = await lib.Get<ISimilarItemsService>().FindAsync(a.Id, Ct);

        var similar = Assert.Single(found, s => s.Kind == SimilarityKind.VisuallySimilar);
        Assert.Equal(b.Id, similar.Item.Id);
        Assert.Equal(1 - 2 / 64.0, similar.Score, 3);
        Assert.False(similar.IsExact);
    }
}
