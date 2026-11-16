using ArchiveX.Application.Preview;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests;

public class ImagePreviewTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly ImagePreviewProvider Provider = new(PreviewLimits.Default);

    private static async Task<(PreviewSource Source, FileTypeInfo Type)> FileAsync(TestDirectory dir, string name, byte[] bytes)
    {
        var source = TestSources.For(Synthetic.Write(dir.Combine(name), bytes));
        return (source, await TestSources.TypeOfAsync(source));
    }

    [Fact]
    public async Task Png_preview_reports_dimensions_and_releases_the_file()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "a.png", await Synthetic.PngAsync(320, 200));

        await using var session = (IImagePreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);

        Assert.Equal((320, 200), (session.PixelWidth, session.PixelHeight));
        Assert.Equal((320, 200), (session.Image.Width, session.Image.Height));
        Assert.False(session.IsDownsampled);
        Assert.False(session.CanAnimate);
        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task Exif_orientation_is_applied_to_size_and_pixels()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "rotated.jpg", await Synthetic.JpegAsync(400, 200, orientation: 6));

        var facts = await Provider.ExtractFactsAsync(source, type, Ct);
        Assert.Equal(6, facts.Orientation);
        Assert.Equal((200, 400), (facts.Width, facts.Height));

        await using var session = (IImagePreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
        Assert.Equal((200, 400), (session.Image.Width, session.Image.Height));

        // The red block was at the stored top-left; rotating 90° clockwise moves it to the top-right.
        var px = session.Image.Pixels.ToArray();
        int Red(int x, int y) => px[(((y * session.Image.Width) + x) * 4) + 2];
        Assert.True(Red(session.Image.Width - 5, 5) > 200, "top-right should be red after rotation");
        Assert.True(Red(5, 5) < 150, "top-left should not be red after rotation");
    }

    [Fact]
    public async Task Large_images_are_downsampled_while_decoding()
    {
        using var dir = new TestDirectory();
        var limits = PreviewLimits.Default with { PreviewMaxEdge = 1024, PreviewMaxPixels = 1024 * 768 };
        var (source, type) = await FileAsync(dir, "large.png", await Synthetic.PngAsync(4000, 3000));
        await using var session = (IImagePreviewSession)await new ImagePreviewProvider(limits).OpenAsync(source, type, PreviewOptions.Default, Ct);

        Assert.Equal((4000, 3000), (session.PixelWidth, session.PixelHeight));
        Assert.True(session.IsDownsampled);
        Assert.True(session.Image.Width <= 1024 && (long)session.Image.Width * session.Image.Height <= 1024 * 768);
        Assert.InRange(session.Image.Width / (double)session.Image.Height, 1.32, 1.35);

        // Full resolution would be 48 MB of BGRA; the retained buffer is the downsampled one (≤ 3 MB).
        Assert.Equal((long)session.Image.Width * session.Image.Height * 4, session.Image.Pixels.Length);
    }

    [Fact]
    public async Task Declared_pixel_bombs_are_refused_before_decoding()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "bomb.png", Synthetic.PngHeaderOnly(100_000, 100_000));
        Assert.Equal(ContentFormat.Png, type.Format);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => Provider.OpenAsync(source, type, PreviewOptions.Default, Ct));
        Assert.Equal(PreviewFailure.TooLarge, ex.Reason);
        await Assert.ThrowsAsync<PreviewException>(() => Provider.CreateThumbnailAsync(source, type, 96, Ct));
    }

    [Fact]
    public async Task Oversized_files_are_refused_without_reading()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "a.png", await Synthetic.PngAsync(10, 10));
        var tiny = new ImagePreviewProvider(PreviewLimits.Default with { MaxImageFileBytes = 16 });

        var ex = await Assert.ThrowsAsync<PreviewException>(() => tiny.OpenAsync(source, type, PreviewOptions.Default, Ct));
        Assert.Equal(PreviewFailure.TooLarge, ex.Reason);
    }

    public static TheoryData<string> CorruptKinds() => ["truncated", "garbage-after-header"];

    [Theory]
    [MemberData(nameof(CorruptKinds))]
    public async Task Corrupt_jpegs_fail_cleanly(string kind)
    {
        using var dir = new TestDirectory();
        var jpeg = await Synthetic.JpegAsync(300, 300);
        var bytes = kind == "truncated" ? Synthetic.Truncate(jpeg, 300) : Synthetic.Garbage(20_000, jpeg[..20]);
        var (source, type) = await FileAsync(dir, "broken.jpg", bytes);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => Provider.OpenAsync(source, type, PreviewOptions.Default, Ct));
        Assert.Equal(PreviewFailure.Corrupt, ex.Reason);
        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task Animated_gifs_can_animate_and_report_frames()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "anim.gif", await Synthetic.AnimatedGifAsync(64, 48, 5));

        await using var session = (IImagePreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);

        Assert.True(session.CanAnimate);
        Assert.Equal(5, session.Facts.FrameCount);
        var bytes = await session.ReadAnimationAsync(Ct);
        Assert.Equal(source.Length, bytes.Length);
    }

    [Fact]
    public async Task Bmp_tiff_and_transparent_png_decode()
    {
        using var dir = new TestDirectory();
        foreach (var (name, bytes) in new[]
        {
            ("a.bmp", await Synthetic.BmpAsync(33, 17)),
            ("a.tif", await Synthetic.TiffAsync(33, 17)),
            ("alpha.png", await Synthetic.PngAsync(33, 17, alpha: 128)),
        })
        {
            var (source, type) = await FileAsync(dir, name, bytes);
            var thumb = await Provider.CreateThumbnailAsync(source, type, 16, Ct);
            Assert.True(thumb.Width <= 16 && thumb.Height <= 16, name);
            Assert.Equal(name == "alpha.png", thumb.HasTransparency());
        }
    }

    [Fact]
    public async Task Webp_decodes_when_the_windows_codec_is_installed()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "tiny.webp", Synthetic.TinyWebp);
        try
        {
            await using var session = (IImagePreviewSession)await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct);
            Assert.Equal((1, 1), (session.PixelWidth, session.PixelHeight));
        }
        catch (PreviewException ex) when (ex.Reason == PreviewFailure.NotSupported)
        {
            Assert.Skip("The WebP codec (Web Media Extensions) is not installed on this machine.");
        }
    }

    [Fact]
    public async Task Cancellation_is_honored()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "a.png", await Synthetic.PngAsync(2000, 2000));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider.OpenAsync(source, type, PreviewOptions.Default, cts.Token));
        Assert.True(PreviewHost.IsUnlocked(source.Path));
    }

    [Fact]
    public async Task A_file_modified_while_decoding_is_not_presented()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "a.png", await Synthetic.PngAsync(50, 50));
        File.AppendAllText(source.Path, "x"); // the resolved source no longer matches the file

        var ex = await Assert.ThrowsAsync<PreviewException>(() => Provider.OpenAsync(source, type, PreviewOptions.Default, Ct));
        Assert.Equal(PreviewFailure.ChangedDuringRead, ex.Reason);
    }

    [Fact]
    public async Task Previews_never_modify_the_source()
    {
        using var dir = new TestDirectory();
        var (source, type) = await FileAsync(dir, "rotated.jpg", await Synthetic.JpegAsync(120, 80, orientation: 8));
        var before = PreviewHost.Snapshot(dir.Path);

        await Provider.ExtractFactsAsync(source, type, Ct);
        await (await Provider.OpenAsync(source, type, PreviewOptions.Default, Ct)).DisposeAsync();
        await Provider.CreateThumbnailAsync(source, type, 64, Ct);

        Assert.Equal(before, PreviewHost.Snapshot(dir.Path));
    }
}
