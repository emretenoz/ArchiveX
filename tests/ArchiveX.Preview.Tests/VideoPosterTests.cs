using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Media;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;
using Windows.UI;

namespace ArchiveX.Preview.Tests;

/// <summary>Phase 13.2: poster frames decoded from the stream, so vault copies (no file name for the shell) get one too.</summary>
public sealed class VideoPosterTests : IDisposable
{
    /// <summary>A managed blob is named by its hash: no extension for the shell to go by.</summary>
    private const string BlobName = "5d41402abc4b2a76b9719d911017c592ae2f6a5b1d6e8d4c2f9e0a7b3c8d1e2f";

    private readonly TestDirectory _dir = new();
    private readonly MediaWorkerPool _pool = new(new MediaWorkerOptions { StartTimeout = TimeSpan.FromSeconds(15) });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _pool.Dispose();
        _dir.Dispose();
    }

    private async Task<(PreviewSource Source, FileTypeInfo Type)> VaultCopyAsync(bool wmv, params (Color, TimeSpan)[] clips)
    {
        var made = await SyntheticVideo.WriteAsync(_dir.Combine("made" + (wmv ? ".wmv" : ".mp4")), wmv, clips);
        var blob = _dir.Combine("vault", BlobName);
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.Copy(made, blob);
        var source = TestSources.For(blob, StorageKind.Managed) with { Extension = wmv ? "wmv" : "mp4" };
        return (source, await TestSources.TypeOfAsync(source));
    }

    private static void AssertMostly(RasterImage image, Color color)
    {
        var px = image.Pixels.Span;
        var centre = (((image.Height / 2) * image.Width) + (image.Width / 2)) * 4;
        Assert.InRange(px[centre], color.B - 24, color.B + 24);
        Assert.InRange(px[centre + 1], color.G - 24, color.G + 24);
        Assert.InRange(px[centre + 2], color.R - 24, color.R + 24);
        Assert.Equal(255, px[centre + 3]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_vault_copy_gets_a_poster_frame_in_process(bool wmv)
    {
        var (source, type) = await VaultCopyAsync(wmv, (SyntheticVideo.Teal, TimeSpan.FromSeconds(3)));
        var provider = new MediaPreviewProvider(PreviewLimits.Default);
        Assert.Equal(ContentCategory.Video, type.Category);
        Assert.True(provider.CanCreateThumbnail(source, type));

        var poster = await provider.CreateThumbnailAsync(source, type, 128, Ct);

        Assert.Equal(128, Math.Max(poster.Width, poster.Height));
        Assert.InRange(poster.Width / (double)poster.Height, 1.25, 1.42); // QVGA 320×240 (4:3)
        AssertMostly(poster, SyntheticVideo.Teal);
        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task A_vault_copy_gets_a_poster_frame_through_the_worker_and_the_preview_shows_it()
    {
        var (source, type) = await VaultCopyAsync(false, (SyntheticVideo.Teal, TimeSpan.FromSeconds(3)));
        var provider = new IsolatedMediaProvider(_pool, PreviewLimits.Default);
        var before = PreviewHost.Snapshot(Path.GetDirectoryName(source.Path)!);

        var thumb = await provider.CreateThumbnailAsync(source, type, 96, Ct);
        await using var session = (IMediaPreviewSession)await provider.OpenAsync(source, type, PreviewOptions.Default, Ct);

        AssertMostly(thumb, SyntheticVideo.Teal);
        Assert.NotNull(session.Poster);
        AssertMostly(session.Poster!, SyntheticVideo.Teal);
        Assert.Equal(before, PreviewHost.Snapshot(Path.GetDirectoryName(source.Path)!)); // the vault copy is only read
        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task A_dark_leader_is_skipped_for_a_later_frame()
    {
        var (source, type) = await VaultCopyAsync(false, (SyntheticVideo.Black, TimeSpan.FromSeconds(2)), (SyntheticVideo.Teal, TimeSpan.FromSeconds(8)));

        var poster = await new MediaPreviewProvider(PreviewLimits.Default).CreateThumbnailAsync(source, type, 64, Ct);

        AssertMostly(poster, SyntheticVideo.Teal); // 10 % (1 s) is black; the middle (5 s) is used
    }

    [Fact]
    public async Task An_all_dark_video_still_gets_its_first_frame()
    {
        var (source, type) = await VaultCopyAsync(false, (SyntheticVideo.Black, TimeSpan.FromSeconds(2)));

        var poster = await new MediaPreviewProvider(PreviewLimits.Default).CreateThumbnailAsync(source, type, 64, Ct);

        AssertMostly(poster, SyntheticVideo.Black);
    }

    public static TheoryData<string, byte[]> Damaged() => new()
    {
        { "garbage-mp4", Synthetic.Garbage(200_000, "\0\0\0\u0018ftypisom\0\0\u0002\0isomiso2"u8.ToArray()) },
        { "garbage-mkv", Synthetic.Garbage(200_000, [0x1A, 0x45, 0xDF, 0xA3]) },
        { "empty-moov", MediaFixtures.Mp4("isom") },
    };

    [Theory]
    [MemberData(nameof(Damaged))]
    public async Task A_damaged_vault_video_fails_cleanly_in_the_worker(string name, byte[] bytes)
    {
        var blob = Synthetic.Write(_dir.Combine("vault-" + name, BlobName), bytes);
        var source = TestSources.For(blob, StorageKind.Managed) with { Extension = name.EndsWith("mkv", StringComparison.Ordinal) ? "mkv" : "mp4" };
        var type = await TestSources.TypeOfAsync(source);
        var provider = new IsolatedMediaProvider(_pool, PreviewLimits.Default);

        var ex = await Record.ExceptionAsync(() => provider.CreateThumbnailAsync(source, type, 96, Ct));

        Assert.IsType<PreviewException>(ex);
        Assert.True(PreviewHost.IsUnlocked(source.Path));

        // The worker (or a fresh one) still serves the next request.
        var (good, goodType) = await VaultCopyAsync(false, (SyntheticVideo.Teal, TimeSpan.FromSeconds(1)));
        AssertMostly(await provider.CreateThumbnailAsync(good, goodType, 64, Ct), SyntheticVideo.Teal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task A_rotated_recording_is_shown_upright(int degrees)
    {
        // The picture's top-left quarter is red; the track matrix says "turn clockwise by `degrees` to display" (as phones write it).
        var png = Synthetic.Write(_dir.Combine("still.png"), await Synthetic.PngAsync(320, 240));
        var made = await SyntheticVideo.WritePictureAsync(_dir.Combine("still.mp4"), png, TimeSpan.FromSeconds(2));
        SyntheticVideo.RotateTrack(made, degrees);
        var blob = _dir.Combine("vault-rot", BlobName);
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.Copy(made, blob);
        var source = TestSources.For(blob, StorageKind.Managed) with { Extension = "mp4" };
        var type = await TestSources.TypeOfAsync(source);

        var poster = await new IsolatedMediaProvider(_pool, PreviewLimits.Default).CreateThumbnailAsync(source, type, 128, Ct);

        var portrait = degrees is 90 or 270;
        Assert.Equal(portrait, poster.Height > poster.Width);
        // Where the red corner ends up after turning clockwise.
        var (fx, fy) = degrees switch { 90 => (0.9, 0.1), 180 => (0.9, 0.9), 270 => (0.1, 0.9), _ => (0.1, 0.1) };
        var i = (((int)(poster.Height * fy) * poster.Width) + (int)(poster.Width * fx)) * 4;
        var px = poster.Pixels.Span;
        Assert.True(px[i + 2] > 200 && px[i + 1] < 60 && px[i] < 60, $"{degrees}°: pixel at ({fx},{fy}) is B{px[i]} G{px[i + 1]} R{px[i + 2]}");
    }

    [Fact]
    public async Task Cancellation_stops_the_frame_read()
    {
        var (source, type) = await VaultCopyAsync(false, (SyntheticVideo.Teal, TimeSpan.FromSeconds(2)));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MediaPreviewProvider(PreviewLimits.Default).CreateThumbnailAsync(source, type, 64, cts.Token));
    }

    [Fact]
    public void Positions_are_ten_percent_capped_then_the_middle()
    {
        Assert.Equal([0L], VideoFrames.Positions(0));
        Assert.Equal([TimeSpan.FromSeconds(1).Ticks, TimeSpan.FromSeconds(5).Ticks], VideoFrames.Positions(TimeSpan.FromSeconds(10).Ticks));
        Assert.Equal([TimeSpan.FromSeconds(30).Ticks, TimeSpan.FromMinutes(30).Ticks], VideoFrames.Positions(TimeSpan.FromHours(1).Ticks));
    }

    [Fact]
    public void Mean_luma_of_black_white_and_teal()
    {
        Assert.Equal(0, VideoFrames.MeanLuma(new byte[4 * 100]), 1);
        Assert.Equal(255, VideoFrames.MeanLuma(Enumerable.Repeat((byte)255, 4 * 100).ToArray()), 1);
        Assert.InRange(VideoFrames.MeanLuma(Enumerable.Range(0, 400).Select(i => (i % 4) switch { 0 => (byte)136, 1 => (byte)150, 2 => (byte)0, _ => (byte)255 }).ToArray()), 100, 110);
        Assert.Equal(0, VideoFrames.MeanLuma([]), 1);
    }
}
