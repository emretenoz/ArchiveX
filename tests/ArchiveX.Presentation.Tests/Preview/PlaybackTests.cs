using ArchiveX.App.ViewModels;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests.Preview;

/// <summary>Audit AUD-007: "Play" on a file that disappeared after the preview opened.</summary>
public class PlaybackTests
{
    /// <summary>A media session over a real file; Windows media decoding is not involved.</summary>
    private sealed class FileMediaSession(PreviewSource source) : IMediaPreviewSession
    {
        public PreviewKind Kind => PreviewKind.Media;

        public PreviewSource Source { get; } = source;

        public FileTypeInfo Type { get; } = new(ContentFormat.Mp3, ContentCategory.Audio, DetectionBasis.Signature, "audio/mpeg");

        public MediaFacts Facts => MediaFacts.Empty;

        public RasterImage? Poster => null;

        public bool IsPlayable => true;

        public bool Disposed { get; private set; }

        public Stream OpenPlaybackStream() => new FileStream(Source.Path, FileMode.Open, FileAccess.Read, FileShare.Read);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MediaPreviewService(IPreviewService inner) : IPreviewService
    {
        public FileMediaSession? Session { get; private set; }

        public Task<ItemPreviewInfo> DescribeAsync(Guid itemId, CancellationToken cancellationToken = default) => inner.DescribeAsync(itemId, cancellationToken);

        public async Task<PreviewOpenResult> OpenAsync(Guid itemId, PreviewOptions options, CancellationToken cancellationToken = default)
        {
            var real = await inner.OpenAsync(itemId, options, cancellationToken);
            if (real.Session is { } s)
            {
                await s.DisposeAsync();
            }

            Session = new FileMediaSession(real.Source!);
            return new PreviewOpenResult(PreviewOpenStatus.Opened, Session) { Source = real.Source, SourceStatus = real.SourceStatus, Type = Session.Type };
        }

        public Task<string> PrepareExternalOpenAsync(Guid itemId, CancellationToken cancellationToken = default) => inner.PrepareExternalOpenAsync(itemId, cancellationToken);
    }

    [Fact]
    public async Task Play_on_a_file_deleted_after_opening_reports_a_message_instead_of_throwing()
    {
        MediaPreviewService? media = null;
        using var host = await PresentationHost.CreateAsync(s => s.Decorate<IPreviewService>((inner, _) => media = new MediaPreviewService(inner)));
        var id = await PreviewRequestTests.AddTextFileAsync(host, "song.mp3", "not really audio");
        var preview = host.Get<PreviewViewModel>();
        await preview.OpenAsync(id, "song.mp3", "mp3", 0, 1);
        Assert.Equal(PreviewMode.Media, preview.Mode);
        Assert.True(preview.CanPlay);

        File.Delete(host.Library.PathFor("song.mp3"));
        var stream = preview.TryOpenPlaybackStream(out var error);

        Assert.Null(stream);
        Assert.Equal(host.Localizer.Text("Error_Missing"), error);
    }

    [Fact]
    public async Task Play_on_an_existing_file_returns_a_readable_stream()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Decorate<IPreviewService>((inner, _) => new MediaPreviewService(inner)));
        var id = await PreviewRequestTests.AddTextFileAsync(host, "song.mp3", "bytes");
        var preview = host.Get<PreviewViewModel>();
        await preview.OpenAsync(id, "song.mp3", "mp3", 0, 1);

        using var stream = preview.TryOpenPlaybackStream(out var error);

        Assert.Null(error);
        Assert.NotNull(stream);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task Play_after_close_returns_nothing()
    {
        using var host = await PresentationHost.CreateAsync(s => s.Decorate<IPreviewService>((inner, _) => new MediaPreviewService(inner)));
        var id = await PreviewRequestTests.AddTextFileAsync(host, "song.mp3", "bytes");
        var preview = host.Get<PreviewViewModel>();
        await preview.OpenAsync(id, "song.mp3", "mp3", 0, 1);
        await preview.CloseAsync();

        Assert.Null(preview.TryOpenPlaybackStream(out var error));
        Assert.Null(error);
    }
}
