using System.Text;
using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;
using static ArchiveX.Preview.Tests.Fixtures.MediaFixtures;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Phase 13 media analysis of real synthetic files with the production analyzer (WIC, Media Foundation and the bounded metadata
/// readers): image facts and EXIF/XMP/IPTC, GPS, Unicode tags, audio tags (ID3, FLAC, Ogg, RIFF INFO), MP4 boxes, failure states.
/// </summary>
public class MediaAnalyzerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly MediaAnalyzer Analyzer = new(PreviewLimits.Default);

    private static async Task<MediaAnalysis> AnalyzeAsync(TestDirectory dir, string name, byte[] bytes, StorageKind kind = StorageKind.Referenced)
    {
        var source = TestSources.For(Synthetic.Write(dir.Combine(name), bytes), kind);
        return await Analyzer.AnalyzeAsync(source, await TestSources.TypeOfAsync(source), Ct);
    }

    // ------------------------------------------------------------------ images

    [Fact]
    public async Task Jpeg_with_exif_records_camera_capture_and_exposure_facts()
    {
        using var dir = new TestDirectory();
        var jpeg = InsertAfterSoi(await Synthetic.JpegAsync(64, 48), App1Exif(CameraExif(orientation: 6, subSec: "45")));

        var a = await AnalyzeAsync(dir, "foto.jpg", jpeg);

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.Equal(MediaCategory.Image, a.Category);
        Assert.Equal("jpeg", a.Format);
        Assert.Equal("ArchiveX Test Cam", a.CameraMake);
        Assert.Equal("Model Ü-1", a.CameraModel); // UTF-8 in an ASCII tag is kept, not mangled
        Assert.Equal("Lens Co 50mm F1.8", a.Lens); // lens make is not repeated
        Assert.Equal(new DateTime(2024, 5, 1, 10, 20, 30, 450), a.TakenLocal);
        Assert.Equal(DateTimeKind.Unspecified, a.TakenLocal!.Value.Kind);
        Assert.Equal(120, a.TakenOffsetMinutes);
        Assert.Equal(TakenSource.ExifOriginal, a.TakenSource);
        Assert.Equal(1.0 / 250, a.ExposureSeconds!.Value, 9);
        Assert.Equal(2.8, a.FNumber);
        Assert.Equal(400, a.Iso);
        Assert.Equal(50, a.FocalLengthMm);
        Assert.Equal(75, a.FocalLength35mm);
        Assert.Equal(6, a.Orientation);
        Assert.False(a.HasAlpha);
        Assert.Equal(24, a.BitDepth);
        Assert.NotNull(a.PerceptualHash);
        Assert.NotNull(a.DifferenceHash);
        Assert.False(a.HasLocation);
    }

    [Fact]
    public async Task Dimensions_follow_the_displayed_orientation()
    {
        using var dir = new TestDirectory();
        var rotated = await AnalyzeAsync(dir, "dikey.jpg", await Synthetic.JpegAsync(80, 40, orientation: 6));
        var plain = await AnalyzeAsync(dir, "yatay.png", await Synthetic.PngAsync(80, 40, alpha: 128));

        Assert.Equal((40, 80), (rotated.Width!.Value, rotated.Height!.Value)); // 90° rotation: displayed portrait
        Assert.Equal((80, 40), (plain.Width!.Value, plain.Height!.Value));
        Assert.True(plain.HasAlpha);
        Assert.Equal(32, plain.BitDepth);
    }

    [Fact]
    public async Task Gps_coordinates_are_parsed_and_void_or_zero_positions_ignored()
    {
        using var dir = new TestDirectory();
        var withGps = await AnalyzeAsync(dir, "konum.jpg", InsertAfterSoi(await Synthetic.JpegAsync(32, 32), App1Exif(CameraExif(gps: (-33.8568, 151.2153)))));
        var zero = await AnalyzeAsync(dir, "sifir.jpg", InsertAfterSoi(await Synthetic.JpegAsync(32, 32), App1Exif(CameraExif(gps: (0, 0)))));

        Assert.True(withGps.HasLocation);
        Assert.Equal(-33.8568, withGps.Location!.Latitude, 4);
        Assert.Equal(151.2153, withGps.Location.Longitude, 4);
        Assert.Equal(123.4, withGps.Location.AltitudeMeters!.Value, 2);
        Assert.False(zero.HasLocation); // devices without a fix write 0/0
    }

    [Fact]
    public async Task Xmp_and_iptc_fill_values_exif_does_not_have()
    {
        using var dir = new TestDirectory();
        const string xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
            <rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:photoshop="http://ns.adobe.com/photoshop/1.0/"
              xmlns:exif="http://ns.adobe.com/exif/1.0/" photoshop:DateCreated="2023-12-24T18:30:00+03:00"
              exif:GPSLatitude="41,0.5N" exif:GPSLongitude="28,58.8E">
            <dc:title><rdf:Alt><rdf:li xml:lang="x-default">Yılbaşı akşamı</rdf:li></rdf:Alt></dc:title>
            <dc:subject><rdf:Bag><rdf:li>aile</rdf:li><rdf:li>İstanbul</rdf:li></rdf:Bag></dc:subject>
            </rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        var jpeg = InsertAfterSoi(await Synthetic.JpegAsync(32, 32), App1Xmp(xmp), App13Iptc((25, "kar"), (25, "aile"), (5, "IPTC adı")));

        var a = await AnalyzeAsync(dir, "xmp.jpg", jpeg);

        Assert.Equal("Yılbaşı akşamı", a.Title); // XMP before IPTC
        Assert.Equal(["aile", "İstanbul", "kar"], a.Keywords); // duplicates removed, order kept
        Assert.Equal(new DateTime(2023, 12, 24, 18, 30, 0), a.TakenLocal);
        Assert.Equal(180, a.TakenOffsetMinutes);
        Assert.Equal(TakenSource.Xmp, a.TakenSource);
        Assert.Equal(41.00833, a.Location!.Latitude, 4);
        Assert.Equal(28.98, a.Location.Longitude, 4);
    }

    [Fact]
    public async Task Hostile_xmp_with_a_dtd_is_refused_without_expanding_entities()
    {
        using var dir = new TestDirectory();
        const string bomb = """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;">]><x:xmpmeta xmlns:x="adobe:ns:meta/">&b;</x:xmpmeta>""";
        var a = await AnalyzeAsync(dir, "dtd.jpg", InsertAfterSoi(await Synthetic.JpegAsync(32, 32), App1Xmp(bomb)));

        Assert.Equal(MediaAnalysisState.Analyzed, a.State); // the picture itself is fine
        Assert.True(a.Issues.HasFlag(MediaIssues.MalformedMetadata));
        Assert.Null(a.Title);
    }

    [Theory]
    [InlineData("loop")]
    [InlineData("huge-count")]
    [InlineData("offset-outside")]
    [InlineData("truncated")]
    [InlineData("bad-order")]
    public async Task Malformed_exif_is_noted_and_never_crashes(string kind)
    {
        using var dir = new TestDirectory();
        var tiff = CameraExif();
        switch (kind)
        {
            case "loop":
                // Point the EXIF IFD pointer back at IFD0.
                tiff = Tiff([Ascii(0x010F, "Loop"), Long(0x8769, 8)]);
                tiff = Patch(tiff, 0x8769, 8);
                break;
            case "huge-count":
                tiff = Tiff([new TiffEntry(0x010F, 2, int.MaxValue, [0, 0, 0, 0])]);
                break;
            case "offset-outside":
                tiff = Tiff([new TiffEntry(0x0110, 2, 64, BitConverter.GetBytes(0x7FFF_0000u))]);
                break;
            case "truncated":
                tiff = tiff[..30];
                break;
            case "bad-order":
                tiff = [(byte)'X', (byte)'X', .. tiff[2..]];
                break;
        }

        var a = await AnalyzeAsync(dir, kind + ".jpg", InsertAfterSoi(await Synthetic.JpegAsync(32, 32), App1Exif(tiff)));

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.NotEqual(MediaIssues.None, a.Issues & (MediaIssues.MalformedMetadata | MediaIssues.TruncatedMetadata));
        Assert.Null(a.CameraModel);
    }

    /// <summary>Rewrites the value of <paramref name="tag"/> in IFD0 of a little-endian TIFF block.</summary>
    private static byte[] Patch(byte[] tiff, ushort tag, uint value)
    {
        var count = BitConverter.ToUInt16(tiff, 8);
        for (var i = 0; i < count; i++)
        {
            var at = 10 + i * 12;
            if (BitConverter.ToUInt16(tiff, at) == tag)
            {
                BitConverter.GetBytes(value).CopyTo(tiff, at + 8);
            }
        }

        return tiff;
    }

    [Fact]
    public async Task Long_and_control_character_tag_text_is_clipped_and_cleaned()
    {
        using var dir = new TestDirectory();
        var longModel = new string('M', 5000) + "SON";
        var tiff = Tiff([Ascii(0x010F, "Üretici" + (char)0x0007 + "X"), Ascii(0x0110, longModel)]);
        var a = await AnalyzeAsync(dir, "uzun.jpg", InsertAfterSoi(await Synthetic.JpegAsync(32, 32), App1Exif(tiff)));

        Assert.Equal("Üretici X", a.CameraMake);
        Assert.Equal(MediaLimits.MaxTextLength, a.CameraModel!.Length);
        Assert.True(a.Issues.HasFlag(MediaIssues.MetadataLimitReached));
    }

    [Fact]
    public async Task Flat_pictures_get_no_fingerprint()
    {
        using var dir = new TestDirectory();
        var pixels = Enumerable.Repeat(new byte[] { 40, 80, 120, 255 }, 64 * 64).SelectMany(p => p).ToArray();
        var flat = await AnalyzeAsync(dir, "duz.png", await EncodePngAsync(64, 64, pixels));

        Assert.Equal(MediaAnalysisState.Analyzed, flat.State);
        Assert.Null(flat.PerceptualHash);
        Assert.True(flat.Issues.HasFlag(MediaIssues.NoFingerprint));
    }

    [Fact]
    public async Task Animated_gif_records_frames_and_fingerprints_the_first_frame()
    {
        using var dir = new TestDirectory();
        var a = await AnalyzeAsync(dir, "anim.gif", await Synthetic.AnimatedGifAsync(40, 30, 4));

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.Equal(4, a.FrameCount);
        Assert.Equal((40, 30), (a.Width!.Value, a.Height!.Value));
        Assert.NotNull(a.PerceptualHash);
    }

    [Fact]
    public async Task Failure_states_are_explained_per_file()
    {
        using var dir = new TestDirectory();
        var bomb = await AnalyzeAsync(dir, "bomba.png", Synthetic.PngHeaderOnly(30_000, 30_000));
        var truncated = await AnalyzeAsync(dir, "yarim.jpg", Synthetic.Truncate(await Synthetic.JpegAsync(256, 256), 400));
        var garbage = await AnalyzeAsync(dir, "cop.png", Synthetic.Garbage(4096, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        var text = await AnalyzeAsync(dir, "notlar.jpg", Encoding.UTF8.GetBytes("bu bir resim değil"));

        Assert.Equal(MediaAnalysisState.TooLarge, bomb.State);
        Assert.Equal((30_000, 30_000), (bomb.Width!.Value, bomb.Height!.Value)); // declared size is still a fact
        Assert.Null(bomb.PerceptualHash);
        Assert.Equal(MediaAnalysisState.Damaged, truncated.State);
        Assert.Equal(MediaAnalysisState.Damaged, garbage.State);
        Assert.Equal(MediaAnalysisState.Unsupported, text.State);
        Assert.All(new[] { bomb, truncated, garbage, text }, r => Assert.False(string.IsNullOrEmpty(r.Detail)));
    }

    [Fact]
    public async Task Webp_and_heif_depend_on_installed_codecs_and_fail_gracefully()
    {
        using var dir = new TestDirectory();
        var webp = await AnalyzeAsync(dir, "kucuk.webp", Synthetic.TinyWebp);
        Assert.Contains(webp.State, new[] { MediaAnalysisState.Analyzed, MediaAnalysisState.Unsupported });
        if (webp.State == MediaAnalysisState.Analyzed)
        {
            Assert.Equal((1, 1), (webp.Width!.Value, webp.Height!.Value));
        }
        else
        {
            Assert.Equal("no-decoder", webp.Detail);
        }
    }

    // ------------------------------------------------------------------ audio

    [Fact]
    public async Task Id3v2_tags_in_every_text_encoding_are_read()
    {
        using var dir = new TestDirectory();
        var tag = Id3v2(4,
            TextFrame("TIT2", "Şarkı adı ğüşiöç", encoding: 3),
            TextFrame("TPE1", "Sanatçı İsmi", encoding: 1),
            TextFrame("TALB", "Albüm", encoding: 2),
            TextFrame("TCON", "(17)", encoding: 0),
            TextFrame("TRCK", "3/12", encoding: 0),
            TextFrame("TDRC", "2019-05-01", encoding: 0),
            PictureFrame(await Synthetic.PngAsync(20, 20)));
        var a = await AnalyzeAsync(dir, "sarki.mp3", [.. tag, .. MpegFrames(20)]);

        Assert.Equal(MediaCategory.Audio, a.Category);
        Assert.Equal("Şarkı adı ğüşiöç", a.Title);
        Assert.Equal("Sanatçı İsmi", a.Artist);
        Assert.Equal("Albüm", a.Album);
        Assert.Equal("Rock", a.Genre);
        Assert.Equal((3, 12), (a.Track!.Value, a.TrackCount!.Value));
        Assert.Equal(2019, a.Year);
        Assert.True(a.HasCover);
        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
    }

    [Fact]
    public async Task Id3v23_and_id3v1_fallback_are_read()
    {
        using var dir = new TestDirectory();
        var v23 = await AnalyzeAsync(dir, "v23.mp3", [.. Id3v2(3, TextFrame("TIT2", "Eski sürüm", 1, version: 3), TextFrame("TYER", "1999", 0, version: 3)), .. MpegFrames(10)]);
        var v1 = await AnalyzeAsync(dir, "v1.mp3", [.. MpegFrames(10), .. Id3v1("Baslik", "Sanatci", "Album1", "2001", 7, 13)]);

        Assert.Equal("Eski sürüm", v23.Title);
        Assert.Equal(1999, v23.Year);
        Assert.Equal("Baslik", v1.Title);
        Assert.Equal("Sanatci", v1.Artist);
        Assert.Equal("Pop", v1.Genre);
        Assert.Equal(7, v1.Track);
        Assert.False(v1.HasCover);
    }

    [Fact]
    public async Task Malformed_id3_frames_stop_the_walk_without_failing()
    {
        using var dir = new TestDirectory();
        var tag = Id3v2(4, TextFrame("TIT2", "İlk"), [.. "TPE1"u8.ToArray(), 0x7F, 0x7F, 0x7F, 0x7F, 0, 0, 3, 65]);
        var a = await AnalyzeAsync(dir, "bozuk.mp3", [.. tag, .. MpegFrames(10)]);

        Assert.Equal("İlk", a.Title);
        Assert.Null(a.Artist);
        Assert.True(a.Issues.HasFlag(MediaIssues.MalformedMetadata));
    }

    [Fact]
    public async Task Flac_stream_info_comments_and_picture_are_read()
    {
        using var dir = new TestDirectory();
        var comments = VorbisComments("TITLE=Gece", "ARTIST=Ensemble Ç", "ALBUM=Kayıtlar", "GENRE=Klasik", "TRACKNUMBER=2", "TRACKTOTAL=9", "DATE=2021-03-04");
        var a = await AnalyzeAsync(dir, "gece.flac", Flac(48_000, 2, 48_000L * 125, comments, await Synthetic.PngAsync(16, 16)));

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.Equal("Gece", a.Title);
        Assert.Equal("Ensemble Ç", a.Artist);
        Assert.Equal("Kayıtlar", a.Album);
        Assert.Equal((2, 9), (a.Track!.Value, a.TrackCount!.Value));
        Assert.Equal(2021, a.Year);
        Assert.Equal(48_000, a.SampleRate);
        Assert.Equal(2, a.Channels);
        Assert.Equal(TimeSpan.FromSeconds(125), a.Duration);
        Assert.True(a.HasCover);
    }

    [Fact]
    public async Task Ogg_vorbis_header_comments_and_duration_are_read()
    {
        using var dir = new TestDirectory();
        var a = await AnalyzeAsync(dir, "kayit.ogg", OggVorbis(44_100, 1, 44_100L * 61, VorbisComments("TITLE=Rüzgâr", "ARTIST=Doğa")));

        Assert.Equal("Rüzgâr", a.Title);
        Assert.Equal("Doğa", a.Artist);
        Assert.Equal(1, a.Channels);
        Assert.Equal(44_100, a.SampleRate);
        Assert.Equal(61, a.Duration!.Value.TotalSeconds, 1);
    }

    [Fact]
    public async Task Wav_technical_facts_come_from_media_foundation_and_tags_from_riff_info()
    {
        using var dir = new TestDirectory();
        var wav = WithInfo(Synthetic.Wav(TimeSpan.FromSeconds(2), sampleRate: 22_050, channels: 2), ("INAM", "Ton"), ("IART", "Test Sanatçısı"), ("ICRD", "2020"));

        var a = await AnalyzeAsync(dir, "ton.wav", wav);

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.False(a.Issues.HasFlag(MediaIssues.NoStreamFacts));
        Assert.Equal(22_050, a.SampleRate);
        Assert.Equal(2, a.Channels);
        Assert.InRange(a.Duration!.Value.TotalMilliseconds, 1900, 2100);
        Assert.NotNull(a.AudioCodec);
        Assert.Equal("Ton", a.Title);
        Assert.Equal("Test Sanatçısı", a.Artist);
        Assert.Equal(2020, a.Year);
    }

    [Fact]
    public async Task Audio_without_any_readable_stream_or_tag_is_unsupported_or_damaged()
    {
        using var dir = new TestDirectory();
        var a = await AnalyzeAsync(dir, "bos.mp3", MpegFrames(3)[..50]);

        Assert.Contains(a.State, new[] { MediaAnalysisState.Unsupported, MediaAnalysisState.Damaged });
        Assert.NotNull(a.Detail);
    }

    // ------------------------------------------------------------------ video containers

    [Fact]
    public async Task Mp4_boxes_give_rotation_duration_creation_time_tags_and_location()
    {
        using var dir = new TestDirectory();
        var created = new DateTime(2022, 7, 15, 8, 30, 0, DateTimeKind.Utc);
        var mp4 = Mp4("mp42",
            Mvhd(created, 90_500),
            Box("trak", Tkhd(90, 1920, 1080), Box("mdia", Hdlr("vide"))),
            Box("trak", Tkhd(0, 0, 0), Box("mdia", Hdlr("soun"))),
            Box("udta", Box("meta", [0, 0, 0, 0], Hdlr("mdir"), Box("ilst", IlstText("©nam", "Tatil videosu"), IlstText("©ART", "Ben")))),
            QuickTimeMeta(("com.apple.quicktime.creationdate", "2022-07-15T10:30:00+0200"), ("com.apple.quicktime.location.ISO6709", "+40.7128-074.0060+010.000/"),
                ("com.apple.quicktime.make", "Phone Maker"), ("com.apple.quicktime.model", "Phone 1")));

        var a = await AnalyzeAsync(dir, "video.mp4", mp4);

        Assert.Equal(MediaCategory.Video, a.Category);
        Assert.Equal(90, a.Rotation);
        Assert.Equal((1080, 1920), (a.Width!.Value, a.Height!.Value)); // displayed portrait
        Assert.Equal(TimeSpan.FromMilliseconds(90_500), a.Duration);
        Assert.Equal(new DateTime(2022, 7, 15, 10, 30, 0), a.TakenLocal); // the local tag wins over the UTC container time
        Assert.Equal(120, a.TakenOffsetMinutes);
        Assert.Equal(TakenSource.ContainerLocal, a.TakenSource);
        Assert.Equal("Tatil videosu", a.Title);
        Assert.Equal(("Phone Maker", "Phone 1"), (a.CameraMake, a.CameraModel));
        Assert.Equal(40.7128, a.Location!.Latitude, 4);
        Assert.Equal(-74.006, a.Location.Longitude, 4);
        Assert.True(a.HasAudio);
        Assert.True(a.Issues.HasFlag(MediaIssues.NoStreamFacts)); // no media data: container facts only, honestly flagged
        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
    }

    [Fact]
    public async Task Mp4_container_time_without_a_local_tag_is_recorded_as_utc()
    {
        using var dir = new TestDirectory();
        var mp4 = Mp4("mp42", Mvhd(new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc), 1000), Box("trak", Tkhd(0, 640, 480), Box("mdia", Hdlr("vide"))));
        var a = await AnalyzeAsync(dir, "klip.mp4", mp4);

        Assert.Equal(new DateTime(2021, 1, 2, 3, 4, 5), a.TakenLocal);
        Assert.Equal(0, a.TakenOffsetMinutes);
        Assert.Equal(TakenSource.ContainerUtc, a.TakenSource);
        Assert.Equal(0, a.Rotation);
        Assert.Equal((640, 480), (a.Width!.Value, a.Height!.Value));
    }

    [Fact]
    public async Task Mp4_with_impossible_box_sizes_is_handled()
    {
        using var dir = new TestDirectory();
        byte[] bad = [.. Box("ftyp", [.. "mp42"u8.ToArray(), 0, 0, 0, 0, .. "mp42"u8.ToArray()]), 0x7F, 0xFF, 0xFF, 0xFF, .. "moov"u8.ToArray(), 1, 2, 3];
        var a = await AnalyzeAsync(dir, "bozuk.mp4", bad);

        Assert.True(a.Issues.HasFlag(MediaIssues.TruncatedMetadata) || a.State != MediaAnalysisState.Analyzed);
    }

    [Fact]
    public async Task Vault_blobs_without_extension_are_analysed_by_content()
    {
        using var dir = new TestDirectory();
        var tag = Id3v2(4, TextFrame("TIT2", "Kasadaki şarkı"));
        var a = await AnalyzeAsync(dir, "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", [.. tag, .. MpegFrames(10)], StorageKind.Managed);

        Assert.Equal("Kasadaki şarkı", a.Title);
        Assert.Equal("mp3", a.Format);
    }

    [Fact]
    public async Task Analysis_never_changes_the_file()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("files", "foto.jpg"), InsertAfterSoi(await Synthetic.JpegAsync(64, 64), App1Exif(CameraExif(gps: (41, 29)))));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var before = PreviewHost.Snapshot(dir.Combine("files"));
        var source = TestSources.For(path, StorageKind.Referenced);

        var a = await Analyzer.AnalyzeAsync(source, await TestSources.TypeOfAsync(source), Ct);

        Assert.Equal(MediaAnalysisState.Analyzed, a.State);
        Assert.Equal(before, PreviewHost.Snapshot(dir.Combine("files")));
        Assert.True(PreviewHost.IsUnlocked(path));
    }

    [Fact]
    public async Task A_file_replaced_during_analysis_records_nothing()
    {
        using var dir = new TestDirectory();
        var path = Synthetic.Write(dir.Combine("degisen.jpg"), await Synthetic.JpegAsync(64, 64));
        var source = TestSources.For(path, StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        File.WriteAllBytes(path, await Synthetic.JpegAsync(65, 64)); // replaced after the source was resolved

        var ex = await Assert.ThrowsAsync<PreviewException>(() => Analyzer.AnalyzeAsync(source, type, Ct));
        Assert.Equal(PreviewFailure.ChangedDuringRead, ex.Reason);
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        using var dir = new TestDirectory();
        var source = TestSources.For(Synthetic.Write(dir.Combine("a.png"), await Synthetic.PngAsync(64, 64)), StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Analyzer.AnalyzeAsync(source, type, cts.Token));
    }

    internal static async Task<byte[]> EncodePngAsync(int width, int height, byte[] bgra)
    {
        using var memory = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, memory);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
        await encoder.FlushAsync();
        var bytes = new byte[memory.Size];
        using var reader = new Windows.Storage.Streams.DataReader(memory.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
