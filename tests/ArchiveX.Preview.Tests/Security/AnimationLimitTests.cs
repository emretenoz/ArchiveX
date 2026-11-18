using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Tests.Support;

namespace ArchiveX.Preview.Tests.Security;

/// <summary>
/// Audit AUD-017: animated images are handed to the renderer (XAML) as original bytes, which then decodes every frame itself.
/// Before Phase 13 only frame 0 was checked against the preview pixel limits. Now every frame, the canvas (GIF logical screen)
/// and the frame count are checked; above any limit the downsampled still frame is shown instead of the animation.
/// </summary>
public class AnimationLimitTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static async Task<IImagePreviewSession> OpenAsync(TestDirectory dir, string name, byte[] bytes)
    {
        var provider = new ImagePreviewProvider(PreviewLimits.Default);
        var source = TestSources.For(Synthetic.Write(dir.Combine(name), bytes), StorageKind.Referenced);
        return (IImagePreviewSession)await provider.OpenAsync(source, await TestSources.TypeOfAsync(source), new PreviewOptions(), Ct);
    }

    [Fact]
    public async Task An_ordinary_animation_still_plays()
    {
        using var dir = new TestDirectory();
        await using var session = await OpenAsync(dir, "anim.gif", await Synthetic.AnimatedGifAsync(64, 48, 5));

        Assert.True(session.CanAnimate);
    }

    [Fact]
    public async Task A_later_frame_larger_than_the_limit_disables_animation()
    {
        using var dir = new TestDirectory();
        var gif = MediaFixtures.GifWithLargeSecondFrame(32, 32, 60_000, 60_000); // frame 1 declares 3.6 gigapixels in a few bytes

        await using var session = await OpenAsync(dir, "kotu.gif", gif);

        Assert.False(session.CanAnimate);
        Assert.True(session.Image.Width <= 32); // the still first frame is shown
    }

    [Fact]
    public async Task A_canvas_larger_than_the_limit_disables_animation()
    {
        using var dir = new TestDirectory();
        var gif = MediaFixtures.GifWithLargeSecondFrame(65_000, 65_000, 16, 16);

        try
        {
            await using var session = await OpenAsync(dir, "tuval.gif", gif);
            Assert.False(session.CanAnimate);
        }
        catch (PreviewException ex)
        {
            // Some decoders refuse a frame that does not fit its declared screen; refusing is also safe.
            Assert.Contains(ex.Reason, new[] { PreviewFailure.TooLarge, PreviewFailure.Corrupt });
        }
    }
}
