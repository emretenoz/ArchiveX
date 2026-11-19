using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace ArchiveX.Preview.Media;

/// <summary>
/// Audio and video: technical facts (duration, dimensions, frame rate, codecs, channels) through Media Foundation,
/// which reads a stream with a MIME type and therefore works for extension-less vault blobs too. For referenced
/// files the Windows shell adds tags (title, artist, album) and a poster frame or cover image. No external program
/// is ever started; a file whose codec Windows lacks is reported, not guessed at.
/// </summary>
public sealed class MediaPreviewProvider : IPreviewProvider, IThumbnailProvider
{
    private static readonly HashSet<ContentFormat> Formats =
    [
        ContentFormat.Mp3, ContentFormat.Wav, ContentFormat.Flac, ContentFormat.Ogg, ContentFormat.IsoMedia,
        ContentFormat.Matroska, ContentFormat.Avi, ContentFormat.Asf,
    ];

    private readonly PreviewLimits _limits;

    public MediaPreviewProvider(PreviewLimits limits) => _limits = limits ?? throw new ArgumentNullException(nameof(limits));

    public string Name => "Media (Media Foundation + shell)";

    public PreviewKind Kind => PreviewKind.Media;

    public IReadOnlySet<ContentFormat> SupportedFormats => Formats;

    public PreviewCapabilities Capabilities => PreviewCapabilities.Thumbnail | PreviewCapabilities.FullPreview | PreviewCapabilities.Facts;

    public bool CanHandle(FileTypeInfo type) =>
        type is not null && Formats.Contains(type.Format) && type.Category is ContentCategory.Audio or ContentCategory.Video;

    /// <summary>
    /// Audio with an embedded cover (MP3, FLAC, M4A) gets one for every copy, vault blobs included (Phase 13). Video gets a poster
    /// frame for every copy (Phase 13.2: decoded from the stream, <see cref="VideoFrames"/>). Shell thumbnails (other covers) need the
    /// real file name (extension), so only referenced copies get one.
    /// </summary>
    public bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type) =>
        source is not null && CanHandle(type)
        && (EmbeddedCover.CanHave(type) || type.Category == ContentCategory.Video || HasShellName(source));

    private static bool HasShellName(PreviewSource source) => source.Kind == StorageKind.Referenced && source.Extension.Length > 0;

    public async Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        var (facts, _) = await ReadFactsAsync(source, type, cancellationToken).ConfigureAwait(false);
        return facts;
    }

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        var (facts, playable) = await ReadFactsAsync(source, type, cancellationToken).ConfigureAwait(false);
        RasterImage? poster = null;
        if (CanCreateThumbnail(source, type))
        {
            try
            {
                poster = await CreateThumbnailAsync(source, type, _limits.LargeThumbnailEdge, cancellationToken).ConfigureAwait(false);
            }
            catch (PreviewException)
            {
                // no poster: the preview shows the facts without one
            }
        }

        return new MediaSession(source, type, facts, poster, playable);
    }

    public Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        return Guard.RunAsync(
            async ct =>
            {
                if (EmbeddedCover.CanHave(type) && await EmbeddedCover.ReadAsync(source, type, maxEdge, _limits, ct).ConfigureAwait(false) is { } cover)
                {
                    return cover;
                }

                if (!HasShellName(source))
                {
                    if (type.Category == ContentCategory.Video)
                    {
                        // Vault copies are named by their hash: the shell has nothing to go by, so the frame is decoded from the stream.
                        return await VideoFrames.ReadPosterAsync(source, type, maxEdge, (long)maxEdge * maxEdge, _limits, ct).ConfigureAwait(false);
                    }

                    throw new PreviewException(PreviewFailure.NotSupported, "The file embeds no cover picture.");
                }

                if (await ShellThumbnailAsync(source, maxEdge, ct).ConfigureAwait(false) is { } shell)
                {
                    return shell;
                }

                if (type.Category == ContentCategory.Video)
                {
                    // The shell had only a type icon (for example no thumbnail handler for this container): decode a frame instead.
                    return await VideoFrames.ReadPosterAsync(source, type, maxEdge, (long)maxEdge * maxEdge, _limits, ct).ConfigureAwait(false);
                }

                throw new PreviewException(PreviewFailure.NotSupported, "Windows has no picture for this file (only a type icon).");
            },
            _limits.ThumbnailTimeout,
            cancellationToken);
    }

    private static async Task<RasterImage?> ShellThumbnailAsync(PreviewSource source, int maxEdge, CancellationToken ct)
    {
        SafeFile.EnsurePathMatchesHandle(source); // worker: the shell opens by path; it must still be the file ArchiveX opened
        var file = await StorageFile.GetFileFromPathAsync(source.Path).AsTask(ct).ConfigureAwait(false);
        using var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, (uint)maxEdge, ThumbnailOptions.ResizeThumbnail)
            .AsTask(ct).ConfigureAwait(false);
        if (thumbnail is null || thumbnail.Type != ThumbnailType.Image)
        {
            return null;
        }

        return await WicImaging.DecodeEncodedAsync(thumbnail, maxEdge, (long)maxEdge * maxEdge, ct).ConfigureAwait(false);
    }

    private async Task<(MediaFacts Facts, bool Playable)> ReadFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        MediaFacts? technical = null;
        PreviewException? failure = null;
        try
        {
            technical = await Guard.RunAsync(ct => ReadWithMediaFoundationAsync(source, type, ct), _limits.OperationTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (PreviewException ex)
        {
            failure = ex;
        }

        MediaFacts? tags = null;
        if (source.Kind == StorageKind.Referenced && source.Extension.Length > 0)
        {
            try
            {
                tags = await Guard.RunAsync(ct => ReadShellPropertiesAsync(source, type, ct), _limits.OperationTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (PreviewException)
            {
                // tags are optional
            }
        }

        if (technical is null && (tags is null || tags.IsEmpty))
        {
            throw failure ?? new PreviewException(PreviewFailure.NotSupported, "No media information could be read.");
        }

        var merged = (technical ?? MediaFacts.Empty) with
        {
            Title = tags?.Title,
            Artist = tags?.Artist,
            Album = tags?.Album,
            Duration = technical?.Duration ?? tags?.Duration,
            Width = technical?.Width ?? tags?.Width,
            Height = technical?.Height ?? tags?.Height,
            FrameRate = technical?.FrameRate ?? tags?.FrameRate,
            Bitrate = technical?.Bitrate ?? tags?.Bitrate,
        };
        return (merged, technical is not null);
    }

    internal static async Task<MediaFacts> ReadWithMediaFoundationAsync(PreviewSource source, FileTypeInfo type, CancellationToken ct)
    {
        await using var file = SafeFile.OpenRead(source, sequential: false);
        using var stream = file.AsRandomAccessStream();
        using var media = MediaSource.CreateFromStream(stream, type.MimeType);
        await media.OpenAsync().AsTask(ct).ConfigureAwait(false);
        var item = new MediaPlaybackItem(media);

        var facts = new MediaFacts { Duration = media.Duration is { } d && d > TimeSpan.Zero ? d : null };
        if (item.VideoTracks.Count > 0)
        {
            var video = item.VideoTracks[0].GetEncodingProperties();
            facts = facts with
            {
                Width = video.Width > 0 ? (int)video.Width : null,
                Height = video.Height > 0 ? (int)video.Height : null,
                FrameRate = video.FrameRate.Denominator > 0 && video.FrameRate.Numerator > 0
                    ? Math.Round((double)video.FrameRate.Numerator / video.FrameRate.Denominator, 3)
                    : null,
                VideoCodec = Codec(video.Subtype),
                Bitrate = video.Bitrate > 0 ? video.Bitrate : null,
            };
        }

        if (item.AudioTracks.Count > 0)
        {
            var audio = item.AudioTracks[0].GetEncodingProperties();
            facts = facts with
            {
                AudioChannels = audio.ChannelCount > 0 ? (int)audio.ChannelCount : null,
                SampleRate = audio.SampleRate > 0 ? (int)audio.SampleRate : null,
                AudioCodec = Codec(audio.Subtype),
                Bitrate = facts.Bitrate ?? (audio.Bitrate > 0 ? audio.Bitrate : null),
            };
        }

        if (item.VideoTracks.Count == 0 && item.AudioTracks.Count == 0)
        {
            throw new PreviewException(PreviewFailure.NotSupported, "Windows found no playable audio or video track.");
        }

        return facts;
    }

    private static async Task<MediaFacts> ReadShellPropertiesAsync(PreviewSource source, FileTypeInfo type, CancellationToken ct)
    {
        SafeFile.EnsurePathMatchesHandle(source); // worker: the shell opens by path; it must still be the file ArchiveX opened
        var file = await StorageFile.GetFileFromPathAsync(source.Path).AsTask(ct).ConfigureAwait(false);
        if (type.Category == ContentCategory.Video)
        {
            var video = await file.Properties.GetVideoPropertiesAsync().AsTask(ct).ConfigureAwait(false);
            return new MediaFacts
            {
                Title = Text(video.Title),
                Duration = video.Duration > TimeSpan.Zero ? video.Duration : null,
                Width = video.Width > 0 ? (int)video.Width : null,
                Height = video.Height > 0 ? (int)video.Height : null,
                Bitrate = video.Bitrate > 0 ? video.Bitrate : null,
            };
        }

        var music = await file.Properties.GetMusicPropertiesAsync().AsTask(ct).ConfigureAwait(false);
        return new MediaFacts
        {
            Title = Text(music.Title),
            Artist = Text(music.Artist),
            Album = Text(music.Album),
            Duration = music.Duration > TimeSpan.Zero ? music.Duration : null,
            Bitrate = music.Bitrate > 0 ? music.Bitrate : null,
        };
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Media Foundation subtypes are names ("H264") or GUID strings; GUIDs are shown as their FourCC when they have one.</summary>
    internal static string? Codec(string? subtype)
    {
        if (string.IsNullOrWhiteSpace(subtype))
        {
            return null;
        }

        if (!Guid.TryParse(subtype, out var guid))
        {
            return subtype;
        }

        var bytes = guid.ToByteArray();
        var fourCc = bytes.AsSpan(0, 4);
        var isFourCcBased = bytes.AsSpan(4).SequenceEqual((ReadOnlySpan<byte>)[0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71]);
        if (isFourCcBased && fourCc.ToArray().All(b => b is >= 0x20 and < 0x7F))
        {
            return System.Text.Encoding.ASCII.GetString(fourCc).Trim();
        }

        return isFourCcBased ? "0x" + BitConverter.ToUInt32(fourCc).ToString("X4", System.Globalization.CultureInfo.InvariantCulture) : subtype;
    }

    private sealed class MediaSession(PreviewSource source, FileTypeInfo type, MediaFacts facts, RasterImage? poster, bool playable) : IMediaPreviewSession
    {
        public PreviewKind Kind => PreviewKind.Media;

        public PreviewSource Source { get; } = source;

        public FileTypeInfo Type { get; } = type;

        public MediaFacts Facts { get; } = facts;

        public RasterImage? Poster { get; } = poster;

        public bool IsPlayable { get; } = playable;

        public Stream OpenPlaybackStream() => SafeFile.OpenRead(Source, sequential: false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask; // no handle held; playback streams belong to the caller
    }
}
