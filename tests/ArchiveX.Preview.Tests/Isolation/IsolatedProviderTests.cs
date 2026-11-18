using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests.Isolation;

/// <summary>Phase 13.1: previews, thumbnails, animation and analysis through the real production worker process.</summary>
public sealed class IsolatedProviderTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly MediaWorkerPool _pool = new(new MediaWorkerOptions { StartTimeout = TimeSpan.FromSeconds(15) });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _pool.Dispose();
        _dir.Dispose();
    }

    private async Task<(PreviewSource Source, FileTypeInfo Type)> FileAsync(string name, byte[] content)
    {
        var source = TestSources.For(Synthetic.Write(_dir.Combine(name), content), StorageKind.Referenced);
        return (source, await TestSources.TypeOfAsync(source));
    }

    [Fact]
    public async Task An_image_preview_matches_the_in_process_decoder()
    {
        var (source, type) = await FileAsync("photo.jpg", await Synthetic.JpegAsync(640, 480, orientation: 6));
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);
        var direct = new ImagePreviewProvider(PreviewLimits.Default);

        await using var a = (IImagePreviewSession)await isolated.OpenAsync(source, type, PreviewOptions.Default, Ct);
        await using var b = (IImagePreviewSession)await direct.OpenAsync(source, type, PreviewOptions.Default, Ct);

        Assert.Equal((b.PixelWidth, b.PixelHeight), (a.PixelWidth, a.PixelHeight));
        Assert.Equal((b.Image.Width, b.Image.Height), (a.Image.Width, a.Image.Height));
        Assert.Equal(b.Facts.Orientation, a.Facts.Orientation);
        Assert.Equal(b.Image.Pixels.ToArray(), a.Image.Pixels.ToArray());
    }

    [Fact]
    public async Task A_thumbnail_comes_back_as_checked_pixels()
    {
        var (source, type) = await FileAsync("wide.png", await Synthetic.PngAsync(800, 200));
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);

        var thumb = await isolated.CreateThumbnailAsync(source, type, 128, Ct);

        Assert.Equal((128, 32), (thumb.Width, thumb.Height));
        Assert.Equal(128 * 32 * 4, thumb.Pixels.Length);
    }

    [Fact]
    public async Task A_gif_animation_is_composited_in_the_worker_and_re_encoded_by_ArchiveX()
    {
        var (source, type) = await FileAsync("anim.gif", await Synthetic.AnimatedGifAsync(64, 48, 4));
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);

        await using var session = (IImagePreviewSession)await isolated.OpenAsync(source, type, PreviewOptions.Default, Ct);
        Assert.True(session.CanAnimate);
        var gif = await session.ReadAnimationAsync(Ct);

        // What XAML gets is ArchiveX's own GIF: decode it again and count the frames.
        var reencoded = TestSources.For(Synthetic.Write(_dir.Combine("reencoded.gif"), gif.ToArray()), StorageKind.Referenced);
        var frames = await GifAnimation.ReadAsync(reencoded, PreviewLimits.Default, WorkerProtocol.MaxAnimationPixels, Ct);
        Assert.Equal(4, frames.Count);
        Assert.All(frames, f => Assert.Equal((64, 48), (f.Width, f.Height)));
        Assert.NotEqual(await File.ReadAllBytesAsync(source.Path, Ct), gif.ToArray());
    }

    [Fact]
    public async Task A_corrupt_image_fails_cleanly_and_the_worker_survives()
    {
        var png = await Synthetic.PngAsync(100, 100);
        var broken = png.Take(60).Concat(new byte[200]).ToArray();
        var (source, type) = await FileAsync("broken.png", broken);
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => isolated.CreateThumbnailAsync(source, type, 64, Ct));
        Assert.NotEqual(PreviewFailure.TimedOut, ex.Reason);

        var (good, goodType) = await FileAsync("good.png", png);
        Assert.Equal(64, (await isolated.CreateThumbnailAsync(good, goodType, 64, Ct)).Width);
        Assert.Equal(0, _pool.Statistics.Crashed);
    }

    [Fact]
    public async Task A_decompression_bomb_is_refused_inside_the_worker()
    {
        var (source, type) = await FileAsync("bomb.png", Synthetic.PngHeaderOnly(60_000, 60_000));
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => isolated.OpenAsync(source, type, PreviewOptions.Default, Ct));

        Assert.Equal(PreviewFailure.TooLarge, ex.Reason);
    }

    [Fact]
    public async Task Audio_facts_and_analysis_come_from_the_worker()
    {
        var (source, type) = await FileAsync("tone.wav", Synthetic.Wav(TimeSpan.FromSeconds(2)));
        var media = new IsolatedMediaProvider(_pool, PreviewLimits.Default);
        var analyzer = new IsolatedMediaAnalyzer(_pool, PreviewLimits.Default);

        var facts = await media.ExtractFactsAsync(source, type, Ct);
        var analysis = await analyzer.AnalyzeAsync(source, type, Ct);

        Assert.InRange(facts.Duration!.Value.TotalSeconds, 1.9, 2.1);
        Assert.Equal(MediaAnalysisState.Analyzed, analysis.State);
        Assert.Equal(MediaCategory.Audio, analysis.Category);
        Assert.InRange(analysis.Duration!.Value.TotalSeconds, 1.9, 2.1);
    }

    [Fact]
    public async Task A_file_replaced_by_a_link_is_refused_before_the_worker_sees_it()
    {
        var target = Synthetic.Write(_dir.Combine("real.png"), await Synthetic.PngAsync(20, 20));
        var link = _dir.Combine("link.png");
        try
        {
            File.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("Creating a file symbolic link needs Developer Mode or elevation on this machine.");
        }

        var source = TestSources.For(link, StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(TestSources.For(target, StorageKind.Referenced));
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);
        var requests = _pool.Statistics.Requests;

        var ex = await Assert.ThrowsAsync<PreviewException>(() => isolated.CreateThumbnailAsync(source, type, 16, Ct));

        Assert.Equal(PreviewFailure.Unreadable, ex.Reason);
        Assert.Equal(requests, _pool.Statistics.Requests);
    }

    [Fact]
    public async Task A_file_changed_since_it_was_catalogued_is_reported_as_changed()
    {
        var path = Synthetic.Write(_dir.Combine("moving.png"), await Synthetic.PngAsync(30, 30));
        var source = TestSources.For(path, StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        await File.AppendAllTextAsync(path, "more bytes", Ct);
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);

        var ex = await Assert.ThrowsAsync<PreviewException>(() => isolated.CreateThumbnailAsync(source, type, 16, Ct));

        Assert.Equal(PreviewFailure.ChangedDuringRead, ex.Reason);
    }

    [Fact]
    public async Task An_offline_cloud_placeholder_is_not_handed_to_the_worker_unless_downloading_is_allowed()
    {
        var path = Synthetic.Write(_dir.Combine("cloud.png"), await Synthetic.PngAsync(20, 20));
        var source = TestSources.For(path, StorageKind.Referenced);
        var type = await TestSources.TypeOfAsync(source);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
        var isolated = new IsolatedImageProvider(_pool, PreviewLimits.Default);
        var requests = _pool.Statistics.Requests;
        try
        {
            var ex = await Assert.ThrowsAsync<PreviewException>(() => isolated.CreateThumbnailAsync(source, type, 16, Ct));

            Assert.Equal(PreviewFailure.Unreadable, ex.Reason);
            Assert.Equal(requests, _pool.Statistics.Requests);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }
}
