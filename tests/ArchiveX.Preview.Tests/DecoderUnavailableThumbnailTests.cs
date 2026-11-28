using ArchiveX.Application.Preview;
using ArchiveX.Preview.Isolation;
using ArchiveX.Preview.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace ArchiveX.Preview.Tests;

/// <summary>
/// Check #2 (CHECK2-011): "the decoder is paused or could not be started" is not remembered as "this file has no thumbnail". The next
/// request asks the decoder again; a real decoding failure is still remembered (behaviour kept).
/// </summary>
public class DecoderUnavailableThumbnailTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CountingProvider(Func<int, Exception> failure) : IPreviewProvider, IThumbnailProvider
    {
        public int Calls;

        public string Name => "counting";

        public PreviewKind Kind => PreviewKind.Image;

        public IReadOnlySet<ContentFormat> SupportedFormats { get; } = new HashSet<ContentFormat>();

        public PreviewCapabilities Capabilities => default;

        public bool CanHandle(FileTypeInfo type) => false;

        public Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken) => Task.FromResult(MediaFacts.Empty);

        public Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) => source.Extension?.TrimStart('.') == "probe";

        public Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken) =>
            throw failure(Interlocked.Increment(ref Calls));
    }

    private static async Task<(PreviewHost Host, CountingProvider Provider)> CreateAsync(Func<int, Exception> failure)
    {
        var provider = new CountingProvider(failure);
        var host = await PreviewHost.CreateAsync(configure: s => s.Insert(0, ServiceDescriptor.Singleton<IPreviewProvider>(provider)));
        return (host, provider);
    }

    [Theory]
    [InlineData("breaker")]
    [InlineData("start")]
    public async Task A_paused_or_unstartable_decoder_is_asked_again_next_time(string cause)
    {
        var (host, provider) = await CreateAsync(_ => cause == "breaker"
            ? new PreviewException(PreviewFailure.NotSupported, "Decoding is paused.", new MediaDecoderUnavailableException("The decoder breaker is open."))
            : new PreviewException(PreviewFailure.NotSupported, "The decoder process could not be started.", new System.ComponentModel.Win32Exception(5)));
        using var _ = host;
        var item = await host.AddReferencedFileAsync("resim.probe", [1, 2, 3, 4]);

        var first = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);
        var second = await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.NotEqual(ThumbnailStatus.Ready, first.Status);
        Assert.Equal(2, provider.Calls); // not cached: the decoder was asked twice
        Assert.NotEqual(ThumbnailStatus.NotSupported, second.Status);
    }

    [Fact]
    public async Task A_real_decoding_failure_is_still_remembered()
    {
        var (host, provider) = await CreateAsync(_ => new PreviewException(PreviewFailure.Corrupt, "Damaged."));
        using var _ = host;
        var item = await host.AddReferencedFileAsync("bozuk.probe", [9, 9, 9]);

        await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);
        await host.Thumbnails.GetAsync(item.Id, ThumbnailSize.Small, Ct);

        Assert.Equal(1, provider.Calls);
    }
}
