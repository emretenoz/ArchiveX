using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Application;
using ArchiveX.Application.Persistence;
using ArchiveX.Indexing;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static ArchiveX.Preview.Tests.Fixtures.MediaFixtures;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Opt-in seed for the Phase 13 real-app walkthrough: writes synthetic media files (photos with EXIF and GPS, transformed copies, a
/// burst, tagged audio with covers, an MP4 container, damaged files) under <c>ARCHIVEX_MEDIA_WALK</c>\files, creates a library in
/// <c>ARCHIVEX_MEDIA_WALK</c>\data with that folder registered and scanned and two files imported into the vault. Media analysis is
/// left to the app. Skips unless the variable names an empty folder under %TEMP%.
/// </summary>
public class MediaWalkFixture
{
    private static readonly string? Root = Environment.GetEnvironmentVariable("ARCHIVEX_MEDIA_WALK");

    [Fact]
    public async Task Seed()
    {
        Assert.SkipUnless(Root is not null, "Opt-in Phase 13 walkthrough seed: set ARCHIVEX_MEDIA_WALK to an empty folder under %TEMP%.");
        var root = Path.GetFullPath(Root!);
        Assert.True(root.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase), "Must be under %TEMP%.");
        Assert.False(Directory.Exists(Path.Combine(root, "data")), "Needs an empty folder.");
        var ct = TestContext.Current.CancellationToken;
        var files = Path.Combine(root, "files");
        void Put(string name, byte[] bytes) => Synthetic.Write(Path.Combine(files, name), bytes);

        var sea = await PhotoFixtures.JpegAsync(42);
        Put("deniz.jpg", InsertAfterSoi(sea, App1Exif(CameraExif(taken: "2024:05:01 10:20:30", offset: "+03:00", make: "Canon", model: "EOS R6", gps: (41.0082, 28.9784)))));
        Put("deniz-kucuk.jpg", await PhotoFixtures.TransformAsync(sea, scale: 0.5));
        Put("deniz-sikistirilmis.jpg", await PhotoFixtures.TransformAsync(sea, quality: 0.3f));
        Put("orman.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(43), App1Exif(CameraExif(taken: "2023:09:12 16:05:00", offset: null, make: "Nikon", model: "Z6"))));
        for (var i = 0; i < 3; i++)
        {
            Put($"seri-{i + 1}.jpg", InsertAfterSoi(await PhotoFixtures.JpegAsync(60 + i), App1Exif(CameraExif(taken: $"2023:08:01 12:00:0{i}", make: "Sony", model: "A7"))));
        }

        Put("dikey.jpg", await PhotoFixtures.JpegAsync(44, 480, 640));
        Put("animasyon.gif", await Synthetic.AnimatedGifAsync(120, 90, 6));
        Put("bozuk.jpg", Synthetic.Garbage(4096, [0xFF, 0xD8, 0xFF, 0xE0]));
        var cover = await Synthetic.PngAsync(200, 200);
        Put("sarki.mp3", [.. Id3v2(4, TextFrame("TIT2", "Gece Yolculuğu"), TextFrame("TPE1", "Örnek Grup"), TextFrame("TALB", "Sentetik Albüm"),
            TextFrame("TCON", "Caz"), TextFrame("TRCK", "3/9"), TextFrame("TDRC", "2021"), PictureFrame(cover)), .. MpegFrames(200)]);
        Put("kayit.flac", Flac(48_000, 2, 48_000L * 95, VorbisComments("TITLE=Kayıt", "ARTIST=Test Topluluğu", "ALBUM=Arşiv", "DATE=2019")));
        Put("ton.wav", WithInfo(Synthetic.Wav(TimeSpan.FromSeconds(4), 44_100, 2), ("INAM", "Ton"), ("IART", "Sentez")));
        Put("klip.mp4", Mp4("mp42", Mvhd(new DateTime(2022, 7, 15, 7, 30, 0, DateTimeKind.Utc), 75_000),
            Box("trak", Tkhd(90, 1920, 1080), Box("mdia", Hdlr("vide"))),
            QuickTimeMeta(("com.apple.quicktime.creationdate", "2022-07-15T10:30:00+0300"), ("com.apple.quicktime.location.ISO6709", "+38.4237+027.1428/"))));

        // Phase 13.2: a real (encoded) video, a tagged Matroska container and a HEIC with EXIF; the same video also goes to the vault.
        var realVideo = await SyntheticVideo.WriteAsync(Path.Combine(files, "gercek-klip.mp4"), wmv: false,
            (SyntheticVideo.Black, TimeSpan.FromSeconds(1)), (SyntheticVideo.Teal, TimeSpan.FromSeconds(9)));
        Put("etiketli.mkv", ContainerFixtures.Matroska(
            ContainerFixtures.El(0x1549A966, ContainerFixtures.Float(0x4489, 125_000), ContainerFixtures.Date(0x4461, new DateTime(2023, 8, 14, 18, 30, 5, DateTimeKind.Utc))),
            ContainerFixtures.El(0x1654AE6B, ContainerFixtures.VideoTrack("V_VP9", 1280, 720)),
            ContainerFixtures.El(0x1254C367, ContainerFixtures.TagAt(50, ContainerFixtures.SimpleTag("TITLE", "Kapadokya"), ContainerFixtures.SimpleTag("ARTIST", "Gezi Ekibi"))),
            tagsAfterClusters: true));
        Put("telefon.heic", ContainerFixtures.Heif(CameraExif(taken: "2024:06:02 08:15:00", offset: "+03:00", make: "Telefon", model: "X1")));

        var paths = new AppPaths(Path.Combine(root, "data"));
        paths.EnsureDirectories();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage().AddArchiveXIndexing();
        await using (var provider = services.BuildServiceProvider())
        {
            await provider.GetRequiredService<ILibraryDatabase>().InitializeAsync(ct);
            var source = await provider.GetRequiredService<ISourceService>().RegisterAsync(files, "Medya örnekleri", ct);
            await provider.GetRequiredService<IFolderScanner>().ScanAsync(source.Id, null, ct);
            var originals = Path.Combine(root, "import");
            var importer = provider.GetRequiredService<IManagedImporter>();
            var vaultSong = Synthetic.Write(Path.Combine(originals, "kasadaki-sarki.mp3"),
                [.. Id3v2(3, TextFrame("TIT2", "Kasa Şarkısı", 0, version: 3), PictureFrame(await Synthetic.PngAsync(160, 160), version: 3)), .. MpegFrames(100)]);
            var vaultPhoto = Synthetic.Write(Path.Combine(originals, "kasadaki-foto.jpg"), await PhotoFixtures.JpegAsync(70));
            await importer.ImportAsync(new ImportRequest(vaultSong), null, ct);
            await importer.ImportAsync(new ImportRequest(vaultPhoto), null, ct);
            var vaultVideo = await SyntheticVideo.WriteAsync(Path.Combine(originals, "kasadaki-video.mp4"), wmv: false,
                (SyntheticVideo.Black, TimeSpan.FromSeconds(1)), (Windows.UI.Color.FromArgb(255, 230, 120, 30), TimeSpan.FromSeconds(14)));
            await importer.ImportAsync(new ImportRequest(vaultVideo), null, ct);
        }

        SqliteConnection.ClearAllPools();
    }
}
