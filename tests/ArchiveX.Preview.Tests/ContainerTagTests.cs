using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;
using static ArchiveX.Preview.Tests.Fixtures.ContainerFixtures;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 13.2: Matroska/WebM and ASF tags, EXIF and XMP inside HEIF — synthetic containers through the production analyzer
/// (and the worker), hostile variants included. Files are only read (snapshots compared).
/// </summary>
public sealed class ContainerTagTests : IDisposable
{
    private static readonly DateTime Recorded = new(2023, 8, 14, 18, 30, 5, DateTimeKind.Utc);

    private readonly TestDirectory _dir = new();
    private readonly MediaAnalyzer _analyzer = new(PreviewLimits.Default);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private async Task<MediaAnalysis> AnalyzeAsync(string name, byte[] bytes, StorageKind kind = StorageKind.Referenced)
    {
        var source = TestSources.For(Synthetic.Write(_dir.Combine(name), bytes), kind);
        var type = await TestSources.TypeOfAsync(source);
        var before = PreviewHost.Snapshot(_dir.Path);
        var result = await _analyzer.AnalyzeAsync(source, type, Ct);
        Assert.Equal(before, PreviewHost.Snapshot(_dir.Path));
        Assert.True(PreviewHost.IsUnlocked(source.Path));
        return result;
    }

    private static byte[] MovieInfo(string? title = "Yaz tatili", double durationMs = 83_500, DateTime? date = null) =>
        El(0x1549A966, [Uint(0x2AD7B1, 1_000_000), Float(0x4489, durationMs), .. title is null ? Array.Empty<byte[]>() : [Str(0x7BA9, title)],
            Date(0x4461, date ?? Recorded)]);

    // ------------------------------------------------------------------ Matroska / WebM

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Matroska_info_tracks_and_tags_are_read_also_when_tags_follow_the_clusters(bool tagsAfterClusters)
    {
        var mkv = Matroska(
            MovieInfo(title: null),
            El(0x1654AE6B, VideoTrack("V_MPEG4/ISO/AVC", 1920, 1080), AudioTrack("A_OPUS", 48000, 2)),
            El(0x1254C367,
                TagAt(50, SimpleTag("TITLE", "Kapadokya 2023"), SimpleTag("ARTIST", "Emre Ekip"), SimpleTag("GENRE", "Belgesel"),
                    SimpleTag("DATE_RELEASED", "2023-09-01"))),
            tagsAfterClusters);

        var a = await AnalyzeAsync("gezi.mkv", mkv);

        Assert.Equal(MediaCategory.Video, a.Category);
        Assert.Equal("matroska", a.Format);
        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.True(a.Issues.HasFlag(MediaIssues.NoStreamFacts)); // no real stream: Media Foundation cannot open it
        Assert.Equal("Kapadokya 2023", a.Title);
        Assert.Equal("Emre Ekip", a.Artist);
        Assert.Equal("Belgesel", a.Genre);
        Assert.Equal(2023, a.Year);
        Assert.Equal(83.5, a.Duration!.Value.TotalSeconds, 3);
        Assert.Equal(new DateTime(2023, 8, 14, 18, 30, 5), a.TakenLocal);
        Assert.Equal(0, a.TakenOffsetMinutes);
        Assert.Equal(TakenSource.ContainerUtc, a.TakenSource);
        Assert.Equal((1920, 1080), (a.Width!.Value, a.Height!.Value));
        Assert.Equal("V_MPEG4/ISO/AVC", a.VideoCodec);
        Assert.Equal("A_OPUS", a.AudioCodec);
        Assert.Equal(48000, a.SampleRate);
        Assert.Equal(2, a.Channels);
        Assert.True(a.HasAudio);
    }

    [Fact]
    public async Task Matroska_audio_album_level_title_is_the_album_and_track_level_title_the_title()
    {
        var mka = Matroska(
            MovieInfo(title: null, durationMs: 200_000),
            El(0x1654AE6B, AudioTrack("A_FLAC", 44100, 2)),
            El(0x1254C367,
                TagAt(50, SimpleTag("TITLE", "Anadolu Ezgileri"), SimpleTag("ARTIST", "Topluluk"), SimpleTag("TOTAL_PARTS", "12")),
                TagAt(30, SimpleTag("TITLE", "Uzun İnce Bir Yol"), SimpleTag("PART_NUMBER", "3"))),
            tagsAfterClusters: true);

        var a = await AnalyzeAsync("sarki.mka", mka);

        Assert.Equal(MediaCategory.Audio, a.Category);
        Assert.Equal("Anadolu Ezgileri", a.Album);
        Assert.Equal("Uzun İnce Bir Yol", a.Title);
        Assert.Equal("Topluluk", a.Artist);
        Assert.Equal(3, a.Track);
        Assert.Equal(12, a.TrackCount);
    }

    [Fact]
    public async Task Webm_info_title_is_used_and_unknown_size_clusters_stop_the_walk()
    {
        byte[] webm =
        [
            .. EbmlHeader("webm"),
            .. UnknownSize(0x18538067, MovieInfo(title: "Ekran kaydı"), El(0x1654AE6B, VideoTrack("V_VP9", 1280, 720)),
                UnknownSize(0x1F43B675, new byte[2048])),
        ];

        var a = await AnalyzeAsync("kayit.webm", webm);

        Assert.Equal("Ekran kaydı", a.Title);
        Assert.Equal("V_VP9", a.VideoCodec);
        Assert.Equal((1280, 720), (a.Width!.Value, a.Height!.Value));
    }

    public static TheoryData<string, byte[]> HostileMatroska() => new()
    {
        // Element larger than its parent.
        { "oversized", [.. EbmlHeader(), .. El(0x18538067, [0x15, 0x49, 0xA9, 0x66, 0x01, 0x00, 0x00, 0x00, 0x00, 0x7F, 0xFF, 0xFF, 0xFF])] },
        // Invalid ID/size bytes (0x00 starts no valid vint).
        { "zero-vint", [.. EbmlHeader(), 0x18, 0x53, 0x80, 0x67, 0x00, 0x00, 0x00] },
        // Only the EBML magic.
        { "magic-only", [0x1A, 0x45, 0xDF, 0xA3] },
        // A SeekHead pointing outside the segment and into the middle of an element.
        { "bad-seek", [.. EbmlHeader(), .. El(0x18538067, El(0x114D9B74, El(0x4DBB, El(0x53AB, [0x12, 0x54, 0xC3, 0x67]), El(0x53AC, [0x7F, 0xFF, 0xFF, 0xFF]))),
            El(0x114D9B74, El(0x4DBB, El(0x53AB, [0x12, 0x54, 0xC3, 0x67]), Uint(0x53AC, 3))), Cluster(64))] },
        // Thousands of tiny SimpleTags: the entry budget stops the walk.
        { "tag-flood", Matroska(MovieInfo(), El(0x1654AE6B), El(0x1254C367, TagAt(50, Enumerable.Range(0, 6000).Select(i => SimpleTag("X", "y")).ToArray())), false) },
        // Master element over the 1 MiB read limit.
        { "huge-tags", Matroska(MovieInfo(), El(0x1654AE6B), El(0x1254C367, TagAt(50, SimpleTag("TITLE", new string('a', 1_100_000)))), false) },
    };

    [Theory]
    [MemberData(nameof(HostileMatroska))]
    public async Task Hostile_matroska_never_crashes_and_records_an_explained_state(string name, byte[] bytes)
    {
        var a = await AnalyzeAsync(name + ".mkv", bytes);

        Assert.NotEqual(MediaAnalysisState.NotAnalyzed, a.State);
        Assert.True(a.Title is null || a.Title.Length <= MediaLimits.MaxTextLength);
        if (name is "tag-flood" or "huge-tags")
        {
            Assert.True(a.Issues.HasFlag(MediaIssues.MetadataLimitReached), a.Issues.ToString());
        }
    }

    // ------------------------------------------------------------------ ASF

    [Fact]
    public async Task Asf_header_objects_give_duration_date_tracks_and_tags()
    {
        var wmv = Asf(
            AsfFileProperties(TimeSpan.FromSeconds(95.25), prerollMs: 3000, Recorded),
            AsfStream(video: true),
            AsfStream(video: false),
            AsfContent("Düğün klibi", "Aile"),
            AsfExtended(("WM/AlbumTitle", "Düğün 2023"), ("WM/Genre", "Aile"), ("WM/Year", "2023"), ("WM/TrackNumber", 4u), ("WM/Picture", new byte[] { 1, 2, 3 })));

        var a = await AnalyzeAsync("dugun.wmv", wmv);

        Assert.Equal(MediaCategory.Video, a.Category);
        Assert.Equal("asf", a.Format);
        Assert.Equal("Düğün klibi", a.Title);
        Assert.Equal("Aile", a.Artist);
        Assert.Equal("Düğün 2023", a.Album);
        Assert.Equal("Aile", a.Genre);
        Assert.Equal(2023, a.Year);
        Assert.Equal(4, a.Track);
        Assert.True(a.HasCover);
        Assert.Equal(95.25, a.Duration!.Value.TotalSeconds, 3); // play duration minus preroll
        Assert.Equal(new DateTime(2023, 8, 14, 18, 30, 5), a.TakenLocal);
        Assert.Equal(TakenSource.ContainerUtc, a.TakenSource);
    }

    [Fact]
    public async Task Asf_without_a_date_or_while_broadcasting_records_no_time()
    {
        var a = await AnalyzeAsync("radyo.wma", Asf(AsfFileProperties(TimeSpan.FromSeconds(10), 0, null), AsfStream(video: false), AsfContent("Canlı", "")));
        var live = await AnalyzeAsync("canli.wma", Asf(AsfFileProperties(TimeSpan.FromSeconds(10), 0, Recorded, broadcast: true), AsfStream(video: false), AsfContent("Canlı", "")));

        Assert.Null(a.TakenLocal);
        Assert.Equal(10, a.Duration!.Value.TotalSeconds, 3);
        Assert.Null(live.TakenLocal);
        Assert.Equal("Canlı", live.Title);
    }

    public static TheoryData<string, byte[]> HostileAsf()
    {
        var good = Asf(AsfFileProperties(TimeSpan.FromSeconds(5), 0, Recorded), AsfContent("t", "a"));
        var tooManyObjects = (byte[])good.Clone();
        BitConverter.GetBytes(uint.MaxValue).CopyTo(tooManyObjects, 24);
        var oversizedChild = (byte[])good.Clone();
        BitConverter.GetBytes(ulong.MaxValue).CopyTo(oversizedChild, 30 + 16);
        var lyingHeader = (byte[])good.Clone();
        BitConverter.GetBytes((ulong)int.MaxValue).CopyTo(lyingHeader, 16);
        var badContent = Asf(ContainerFixtures.AsfObject(new Guid("75B22633-668E-11CF-A6D9-00AA0062CE6C"), [0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 0, 0, 1, 2]));
        var badExtended = Asf(ContainerFixtures.AsfObject(new Guid("D2D0A440-E307-11D2-97F0-00A0C95EA850"), [0x05, 0x00, 0xFF, 0x7F, 1, 2]));
        return new()
        {
            { "too-many-objects", tooManyObjects },
            { "oversized-child", oversizedChild },
            { "lying-header", lyingHeader },
            { "bad-content", badContent },
            { "bad-extended", badExtended },
            { "header-only", ContainerFixtures.AsfHeader.ToByteArray() },
        };
    }

    [Theory]
    [MemberData(nameof(HostileAsf))]
    public async Task Hostile_asf_never_crashes(string name, byte[] bytes)
    {
        var a = await AnalyzeAsync(name + ".wma", bytes);

        Assert.NotEqual(MediaAnalysisState.NotAnalyzed, a.State);
    }

    [Fact]
    public async Task A_real_wmv_is_analysed_with_stream_facts_and_its_header_read()
    {
        var path = await SyntheticVideo.WriteAsync(_dir.Combine("gercek.wmv"), wmv: true, (SyntheticVideo.Teal, TimeSpan.FromSeconds(3)));
        var source = TestSources.For(path);

        var a = await _analyzer.AnalyzeAsync(source, await TestSources.TypeOfAsync(source), Ct);

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.False(a.Issues.HasFlag(MediaIssues.NoStreamFacts));
        Assert.Equal(3, a.Duration!.Value.TotalSeconds, 0);
        Assert.Equal((320, 240), (a.Width!.Value, a.Height!.Value));
    }

    // ------------------------------------------------------------------ HEIF

    [Theory]
    [InlineData(false, "heic", true)]
    [InlineData(true, "heic", true)]
    [InlineData(false, "avif", false)]
    public async Task Heif_exif_is_read_from_file_offsets_or_idat(bool inIdat, string brand, bool exifPrefix)
    {
        var heif = Heif(MediaFixtures.CameraExif(orientation: 6, gps: (41.0082, 28.9784)), inIdat: inIdat, brand: brand, exifPrefix: exifPrefix);

        var a = await AnalyzeAsync("telefon." + brand, heif);

        Assert.Equal(MediaCategory.Image, a.Category);
        Assert.Equal("heif", a.Format);
        Assert.Equal("ArchiveX Test Cam", a.CameraMake);
        Assert.Equal(new DateTime(2024, 5, 1, 10, 20, 30), a.TakenLocal);
        Assert.Equal(120, a.TakenOffsetMinutes);
        Assert.Equal(TakenSource.ExifOriginal, a.TakenSource);
        Assert.Equal(400, a.Iso);
        Assert.True(a.HasLocation);
        // No picture data: "not supported" without the HEIF extension, "damaged" with it — the metadata is kept either way.
        Assert.Contains(a.State, new[] { MediaAnalysisState.Unsupported, MediaAnalysisState.Damaged, MediaAnalysisState.Analyzed });
    }

    [Fact]
    public async Task Heif_xmp_fills_what_exif_lacks()
    {
        const string xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:subject><rdf:Bag><rdf:li>tatil</rdf:li><rdf:li>deniz</rdf:li></rdf:Bag></dc:subject>
            </rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        var heif = Heif(MediaFixtures.Tiff([MediaFixtures.Ascii(0x010F, "Telefon"), MediaFixtures.Ascii(0x0110, "X1")]), xmp);

        var a = await AnalyzeAsync("etiketli.heic", heif);

        Assert.Equal("Telefon", a.CameraMake);
        Assert.Equal(["tatil", "deniz"], a.Keywords);
    }

    public static TheoryData<string, byte[]> HostileHeif()
    {
        var good = Heif(MediaFixtures.CameraExif());
        var at = good.AsSpan().IndexOf("iloc"u8);
        var pastEnd = (byte[])good.Clone();
        // iloc v0, after header (4 size + 4 type + 4 version/flags + 2 sizes + 2 count): id(2) dataref(2) extents(2) offset(4) length(4)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(pastEnd.AsSpan(at + 4 + 4 + 2 + 2 + 2 + 2 + 2), 0x7FFFFFF0);
        var hugeLength = (byte[])good.Clone();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(hugeLength.AsSpan(at + 4 + 4 + 2 + 2 + 2 + 2 + 2 + 4), 0x7FFFFFF0);
        var badSizes = (byte[])good.Clone();
        badSizes[at + 8] = 0x33; // offset size 3 is not allowed
        var lyingMeta = (byte[])good.Clone();
        var metaAt = good.AsSpan().IndexOf("meta"u8) - 4;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(lyingMeta.AsSpan(metaAt), 0x7FFFFFFF);
        var exifOffset = Heif(MediaFixtures.CameraExif());
        var exifAt = exifOffset.AsSpan().IndexOf("Exif\0\0"u8) - 4;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(exifOffset.AsSpan(exifAt), 0xFFFFFFFF);
        return new()
        {
            { "past-end", pastEnd },
            { "huge-length", hugeLength },
            { "bad-sizes", badSizes },
            { "lying-meta", lyingMeta },
            { "exif-offset", exifOffset },
            { "ftyp-only", MediaFixtures.Box("ftyp", "heicmif1heic"u8.ToArray()) },
        };
    }

    [Theory]
    [MemberData(nameof(HostileHeif))]
    public async Task Hostile_heif_never_crashes_and_reads_nothing_out_of_bounds(string name, byte[] bytes)
    {
        var a = await AnalyzeAsync(name + ".heic", bytes);

        Assert.NotEqual(MediaAnalysisState.NotAnalyzed, a.State);
        Assert.Null(a.CameraMake); // nothing from outside the item was taken as EXIF
    }

    [Fact]
    public async Task Container_tags_come_through_the_worker_the_same()
    {
        using var pool = new MediaWorkerPool(new MediaWorkerOptions { StartTimeout = TimeSpan.FromSeconds(15) });
        var isolated = new IsolatedMediaAnalyzer(pool, PreviewLimits.Default);
        var files = new (string Name, byte[] Bytes)[]
        {
            ("w.mkv", Matroska(MovieInfo(), El(0x1654AE6B, VideoTrack("V_VP9", 640, 360)), El(0x1254C367, TagAt(50, SimpleTag("ARTIST", "Biz"))), true)),
            ("w.wmv", Asf(AsfFileProperties(TimeSpan.FromSeconds(7), 0, Recorded), AsfStream(video: true), AsfContent("Başlık", "Biz"))),
            ("w.heic", Heif(MediaFixtures.CameraExif())),
        };

        foreach (var (name, bytes) in files)
        {
            var source = TestSources.For(Synthetic.Write(_dir.Combine("worker", name), bytes), StorageKind.Managed);
            var type = await TestSources.TypeOfAsync(source);
            var direct = await _analyzer.AnalyzeAsync(source, type, Ct);
            var viaWorker = await isolated.AnalyzeAsync(source, type, Ct);

            Assert.Equal(direct.State, viaWorker.State);
            Assert.Equal(direct.Title, viaWorker.Title);
            Assert.Equal(direct.Artist, viaWorker.Artist);
            Assert.Equal(direct.CameraMake, viaWorker.CameraMake);
            Assert.Equal(direct.TakenLocal, viaWorker.TakenLocal);
            Assert.Equal(direct.Duration, viaWorker.Duration);
        }
    }
}
