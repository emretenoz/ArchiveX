using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Media;

namespace ArchiveX.Preview.Isolation;

/// <summary>
/// Images through the decoder worker (Phase 13.1): facts, previews and thumbnails are decoded in the worker; ArchiveX receives
/// pixel buffers whose size it checks, never encoded bytes. Animated GIFs are composited in the worker and re-encoded by ArchiveX,
/// so XAML only ever decodes ArchiveX's own encoder output.
/// </summary>
public sealed class IsolatedImageProvider : IPreviewProvider, IThumbnailProvider
{
    private readonly ImagePreviewProvider _shape;
    private readonly MediaWorkerPool _pool;
    private readonly PreviewLimits _limits;

    public IsolatedImageProvider(MediaWorkerPool pool, PreviewLimits limits)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _shape = new ImagePreviewProvider(limits);
    }

    public string Name => "Image (WIC, decoder worker)";

    public PreviewKind Kind => PreviewKind.Image;

    public IReadOnlySet<ContentFormat> SupportedFormats => _shape.SupportedFormats;

    public PreviewCapabilities Capabilities => _shape.Capabilities;

    public bool CanHandle(FileTypeInfo type) => _shape.CanHandle(type);

    public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) => _shape.CanCreateThumbnail(source, type);

    public async Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        var response = await _pool.ExecuteAsync(WorkerOperation.ImageFacts, source, type, _limits, 1, 1, _limits.OperationTimeout, false, cancellationToken)
            .ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return WorkerResults.Clean(WorkerJson.Read<MediaFacts>(response.Json));
    }

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var response = await _pool.ExecuteAsync(WorkerOperation.ImageOpen, source, type, _limits, _limits.PreviewMaxEdge, _limits.PreviewMaxPixels,
            _limits.OperationTimeout, options.AllowOnlineOnlyDownload, cancellationToken).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        var result = WorkerJson.Read<ImageOpenResult>(response.Json);
        var image = WorkerResults.SingleImage(response);
        if (result.PixelWidth < 1 || result.PixelHeight < 1 || result.PixelWidth > 1_000_000 || result.PixelHeight > 1_000_000)
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder reported impossible dimensions.");
        }

        return new Session(_pool, _limits, source, type, WorkerResults.Clean(result.Facts), image, result.PixelWidth, result.PixelHeight,
            result.CanAnimate && type.Format == ContentFormat.Gif && source.Length <= _limits.MaxAnimationBytes);
    }

    public async Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken)
    {
        var response = await _pool.ExecuteAsync(WorkerOperation.ImageThumbnail, source, type, _limits, maxEdge, (long)maxEdge * maxEdge,
            _limits.ThumbnailTimeout, false, cancellationToken).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return WorkerResults.SingleImage(response);
    }

    private sealed class Session(MediaWorkerPool pool, PreviewLimits limits, PreviewSource source, FileTypeInfo type, MediaFacts facts, RasterImage image,
        int width, int height, bool canAnimate) : IImagePreviewSession
    {
        public PreviewKind Kind => PreviewKind.Image;

        public PreviewSource Source { get; } = source;

        public FileTypeInfo Type { get; } = type;

        public MediaFacts Facts { get; } = facts;

        public int PixelWidth { get; } = width;

        public int PixelHeight { get; } = height;

        public RasterImage Image { get; } = image;

        public bool IsDownsampled => Image.Width < PixelWidth || Image.Height < PixelHeight;

        public bool CanAnimate { get; } = canAnimate;

        /// <summary>A GIF encoded by ArchiveX from the frames the worker composited (checked: same canvas size, bounded total).</summary>
        public async Task<ReadOnlyMemory<byte>> ReadAnimationAsync(CancellationToken cancellationToken)
        {
            if (!CanAnimate)
            {
                throw new InvalidOperationException("This image cannot be animated.");
            }

            var response = await pool.ExecuteAsync(WorkerOperation.AnimationFrames, Source, Type, limits, limits.PreviewMaxEdge, limits.PreviewMaxPixels,
                limits.OperationTimeout, false, cancellationToken).ConfigureAwait(false);
            SafeFile.EnsureUnchanged(Source);
            if (response.Images.Count < 1 || response.Images.Count > limits.MaxAnimationFrames
                || response.Images.Any(f => f.Width != response.Images[0].Width || f.Height != response.Images[0].Height))
            {
                throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned inconsistent animation frames.");
            }

            var frames = response.Images.Select(f => new AnimationFrame(f.Width, f.Height, f.DelayMs, f.Pixels)).ToArray();
            return await GifAnimation.EncodeAsync(frames, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// Audio and video through the decoder worker: Media Foundation facts, shell tags and pictures, embedded covers. Playback is the one
/// path that stays in ArchiveX (the user starts it explicitly; the player needs the stream in this process).
/// </summary>
public sealed class IsolatedMediaProvider : IPreviewProvider, IThumbnailProvider
{
    private readonly MediaPreviewProvider _shape;
    private readonly MediaWorkerPool _pool;
    private readonly PreviewLimits _limits;

    public IsolatedMediaProvider(MediaWorkerPool pool, PreviewLimits limits)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _shape = new MediaPreviewProvider(limits);
    }

    public string Name => "Media (Media Foundation + shell, decoder worker)";

    public PreviewKind Kind => PreviewKind.Media;

    public IReadOnlySet<ContentFormat> SupportedFormats => _shape.SupportedFormats;

    public PreviewCapabilities Capabilities => _shape.Capabilities;

    public bool CanHandle(FileTypeInfo type) => _shape.CanHandle(type);

    public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) => _shape.CanCreateThumbnail(source, type);

    public async Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        var response = await _pool.ExecuteAsync(WorkerOperation.MediaFacts, source, type, _limits, 1, 1, Twice(_limits.OperationTimeout), false, cancellationToken)
            .ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return WorkerResults.Clean(WorkerJson.Read<MediaFacts>(response.Json));
    }

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        var edge = _limits.LargeThumbnailEdge;
        var response = await _pool.ExecuteAsync(WorkerOperation.MediaOpen, source, type, _limits, edge, (long)edge * edge, Twice(_limits.OperationTimeout),
            options.AllowOnlineOnlyDownload, cancellationToken).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        var result = WorkerJson.Read<MediaOpenResult>(response.Json);
        var poster = response.Images.Count switch
        {
            0 => null,
            1 => WorkerResults.SingleImage(response),
            _ => throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned more than one poster."),
        };
        return new Session(source, type, WorkerResults.Clean(result.Facts), poster, result.Playable);
    }

    public async Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken)
    {
        var response = await _pool.ExecuteAsync(WorkerOperation.MediaThumbnail, source, type, _limits, maxEdge, (long)maxEdge * maxEdge,
            _limits.ThumbnailTimeout, false, cancellationToken).ConfigureAwait(false);
        SafeFile.EnsureUnchanged(source);
        return WorkerResults.SingleImage(response);
    }

    /// <summary>Media facts are read in two steps (Media Foundation, then the shell), each with the operation time limit.</summary>
    private static TimeSpan Twice(TimeSpan t) => t + t;

    private sealed class Session(PreviewSource source, FileTypeInfo type, MediaFacts facts, RasterImage? poster, bool playable) : IMediaPreviewSession
    {
        public PreviewKind Kind => PreviewKind.Media;

        public PreviewSource Source { get; } = source;

        public FileTypeInfo Type { get; } = type;

        public MediaFacts Facts { get; } = facts;

        public RasterImage? Poster { get; } = poster;

        public bool IsPlayable { get; } = playable;

        public Stream OpenPlaybackStream() => SafeFile.OpenRead(Source, sequential: false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>The decoder worker could not be used for this file now (paused after failures, or it could not be started).</summary>
public sealed class MediaDecoderUnavailableException : IOException
{
    public MediaDecoderUnavailableException()
    {
    }

    public MediaDecoderUnavailableException(string message)
        : base(message)
    {
    }

    public MediaDecoderUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>When the decoder can be tried again at the earliest (the rest of the breaker's cool-down), when known.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>
/// Media analysis through the decoder worker. A worker crash or a protocol violation on a file is recorded for that file as
/// "damaged — the decoder stopped" (so the same bytes are not tried again and again); a hang past the deadline as "took too long";
/// a worker that cannot be used right now (paused, not startable) is not recorded at all (the job skips the file and tries again
/// later). The result is checked and cleaned again here: nothing the worker says is trusted as is.
/// </summary>
public sealed class IsolatedMediaAnalyzer : IMediaAnalyzer
{
    private readonly MediaWorkerPool _pool;
    private readonly PreviewLimits _limits;

    public IsolatedMediaAnalyzer(MediaWorkerPool pool, PreviewLimits limits)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
    }

    /// <summary>Time allowed per decoding step in the worker (the whole file may take two steps plus metadata).</summary>
    public TimeSpan FileTimeout { get; init; } = MediaLimits.FileTimeout;

    public async Task<MediaAnalysis> AnalyzeAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        var category = type.Category switch
        {
            ContentCategory.Image => MediaCategory.Image,
            ContentCategory.Video => MediaCategory.Video,
            ContentCategory.Audio => MediaCategory.Audio,
            _ => (MediaCategory?)null,
        };
        var format = type.Format == ContentFormat.Unknown ? null : type.Format.ToString().ToLowerInvariant();
        if (category is null)
        {
            return MediaAnalysis.Failed(MediaAnalysisState.Unsupported, "not-media", null, format);
        }

        WorkerResponse response;
        try
        {
            response = await _pool.ExecuteAsync(WorkerOperation.Analyze, source, type, _limits, 1, 1, FileTimeout, false, cancellationToken,
                deadline: FileTimeout + FileTimeout).ConfigureAwait(false);
        }
        catch (PreviewException ex) when (ex.InnerException is WorkerCrashedException or WorkerProtocolException)
        {
            return MediaAnalysis.Failed(MediaAnalysisState.Damaged, "decoder-crashed", category, format);
        }
        catch (PreviewException ex) when (ex.Reason == PreviewFailure.TimedOut)
        {
            return MediaAnalysis.Failed(MediaAnalysisState.TimedOut, "timeout", category, format);
        }
        catch (PreviewException ex) when (ex.InnerException is MediaDecoderUnavailableException or System.ComponentModel.Win32Exception)
        {
            throw new MediaDecoderUnavailableException(ex.Message, ex)
            {
                RetryAfter = (ex.InnerException as MediaDecoderUnavailableException)?.RetryAfter ?? _pool.RetryDelay,
            };
        }
        catch (PreviewException ex) when (ex.Reason is not (PreviewFailure.Unreadable or PreviewFailure.ChangedDuringRead))
        {
            // A typed failure reported by the worker itself (the in-process analyzer records these as damaged too).
            return MediaAnalysis.Failed(MediaAnalysisState.Damaged, "decoder-error", category, format);
        }

        SafeFile.EnsureUnchanged(source);
        return WorkerResults.Clean(WorkerJson.Read<MediaAnalysis>(response.Json), category.Value);
    }
}

/// <summary>Checks and cleans what the worker returned before anything else in ArchiveX sees it.</summary>
internal static class WorkerResults
{
    public static RasterImage SingleImage(WorkerResponse response)
    {
        if (response.Images.Count != 1)
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned no picture.");
        }

        var image = response.Images[0];
        return new RasterImage(image.Width, image.Height, image.Pixels);
    }

    public static MediaFacts Clean(MediaFacts facts) => facts with
    {
        Width = Positive(facts.Width),
        Height = Positive(facts.Height),
        Orientation = facts.Orientation is >= 1 and <= 8 ? facts.Orientation : null,
        FrameCount = Positive(facts.FrameCount),
        PageCount = Positive(facts.PageCount),
        Duration = facts.Duration is { } d && d >= TimeSpan.Zero && d < TimeSpan.FromDays(3650) ? d : null,
        FrameRate = facts.FrameRate is > 0 and < 100_000 ? facts.FrameRate : null,
        AudioChannels = facts.AudioChannels is > 0 and < 1024 ? facts.AudioChannels : null,
        SampleRate = Positive(facts.SampleRate),
        Bitrate = facts.Bitrate is > 0 ? facts.Bitrate : null,
        VideoCodec = Text(facts.VideoCodec),
        AudioCodec = Text(facts.AudioCodec),
        Title = Text(facts.Title),
        Artist = Text(facts.Artist),
        Album = Text(facts.Album),
        TextEncoding = Text(facts.TextEncoding),
    };

    public static MediaAnalysis Clean(MediaAnalysis a, MediaCategory expected)
    {
        if (!Enum.IsDefined(a.State) || a.State == MediaAnalysisState.NotAnalyzed)
        {
            throw new PreviewException(PreviewFailure.Corrupt, "The decoder returned an invalid analysis state.");
        }

        return a with
        {
            Category = expected, // decided by ArchiveX's own detection, not by the worker
            Format = a.Format is { Length: <= 32 } f ? f : null,
            Detail = a.Detail is { Length: <= 64 } d ? d : a.Detail is null ? null : "decoder",
            Issues = a.Issues & (MediaIssues)0x3F,
            Width = Positive(a.Width),
            Height = Positive(a.Height),
            FrameCount = Positive(a.FrameCount),
            Duration = a.Duration is { } t && t >= TimeSpan.Zero && t < TimeSpan.FromDays(3650) ? t : null,
            ColorProfile = MediaLimits.CleanText(a.ColorProfile),
            VideoCodec = MediaLimits.CleanText(a.VideoCodec),
            AudioCodec = MediaLimits.CleanText(a.AudioCodec),
            CameraMake = MediaLimits.CleanText(a.CameraMake),
            CameraModel = MediaLimits.CleanText(a.CameraModel),
            Lens = MediaLimits.CleanText(a.Lens),
            Title = MediaLimits.CleanText(a.Title),
            Artist = MediaLimits.CleanText(a.Artist),
            Album = MediaLimits.CleanText(a.Album),
            Genre = MediaLimits.CleanText(a.Genre),
            Keywords = (a.Keywords ?? []).Select(MediaLimits.CleanText).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(MediaLimits.MaxKeywords).ToArray(),
            Location = a.Location is { } p && double.IsFinite(p.Latitude) && double.IsFinite(p.Longitude) && p.Latitude is >= -90 and <= 90
                && p.Longitude is >= -180 and <= 180 ? p with { AltitudeMeters = p.AltitudeMeters is { } alt && double.IsFinite(alt) ? alt : null } : null,
            TakenOffsetMinutes = a.TakenOffsetMinutes is >= -1080 and <= 1080 ? a.TakenOffsetMinutes : null,
            TakenLocal = a.TakenLocal is { } when ? DateTime.SpecifyKind(when, DateTimeKind.Unspecified) : null,
        };
    }

    private static int? Positive(int? value) => value is > 0 ? value : null;

    private static string? Text(string? value) => value is null ? null : MediaFacts.Clip(value);
}
