using ArchiveX.Application.Media;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Media;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Media.Metadata;

namespace ArchiveX.Preview.Media;

/// <summary>
/// Media analysis of one file (Phase 13, ADR-091/092/093), in-process. Images: embedded metadata by bounded structure walking,
/// dimensions/frames through WIC (declared size checked against the limits before any pixel is decoded), then a 32×32 luma
/// decode for the fingerprints. Audio and video: technical facts through Media Foundation (as previews), tags and container
/// facts by bounded structure walking. The file is opened once, read-only with full sharing; after reading, its size and time are
/// compared with the resolved source so nothing from a file that changed mid-read is recorded. No program is started, nothing is
/// written, nothing is fetched from the network.
/// </summary>
public sealed class MediaAnalyzer : IMediaAnalyzer
{
    private readonly PreviewLimits _limits;

    public MediaAnalyzer(PreviewLimits limits) => _limits = limits ?? throw new ArgumentNullException(nameof(limits));

    /// <summary>Per-file time limit (tests shorten it).</summary>
    public TimeSpan FileTimeout { get; init; } = MediaLimits.FileTimeout;

    public async Task<MediaAnalysis> AnalyzeAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        var format = type.Format == ContentFormat.Unknown ? null : type.Format.ToString().ToLowerInvariant();
        var category = type.Category switch
        {
            ContentCategory.Image => MediaCategory.Image,
            ContentCategory.Video => MediaCategory.Video,
            ContentCategory.Audio => MediaCategory.Audio,
            _ => (MediaCategory?)null,
        };
        if (category is null)
        {
            return MediaAnalysis.Failed(MediaAnalysisState.Unsupported, "not-media", null, format);
        }

        MediaAnalysis result;
        try
        {
            result = category == MediaCategory.Image
                ? await AnalyzeImageAsync(source, type, format, cancellationToken).ConfigureAwait(false)
                : await AnalyzeStreamAsync(source, type, category.Value, format, cancellationToken).ConfigureAwait(false);
        }
        catch (PreviewException ex) when (ex.Reason is PreviewFailure.TimedOut)
        {
            return MediaAnalysis.Failed(MediaAnalysisState.TimedOut, "timeout", category, format);
        }

        SafeFile.EnsureUnchanged(source); // a file replaced mid-read records nothing (thrown: transient for the job)
        return type.ExtensionMismatch ? result with { Issues = result.Issues | MediaIssues.ExtensionMismatch } : result;
    }

    private async Task<MediaAnalysis> AnalyzeImageAsync(PreviewSource source, FileTypeInfo type, string? format, CancellationToken cancellationToken)
    {
        var b = new MetadataBuilder();
        if (source.Length > _limits.MaxImageFileBytes)
        {
            return MediaAnalysis.Failed(MediaAnalysisState.TooLarge, "file-too-large", MediaCategory.Image, format);
        }

        return await Guard.RunAsync(async ct =>
        {
            await using var file = SafeFile.OpenRead(source.Path, sequential: false);
            try
            {
                ImageMetadata.Read(new BoundedReader(file), type.Format, b);
            }
            catch (EndOfStreamException)
            {
                b.Note(MediaIssues.TruncatedMetadata); // the file got shorter: EnsureUnchanged reports it
            }

            ct.ThrowIfCancellationRequested();
            file.Position = 0;
            using var stream = file.AsRandomAccessStream();
            Windows.Graphics.Imaging.BitmapDecoder decoder;
            try
            {
                decoder = await WicImaging.CreateDecoderAsync(stream, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = Guard.Map(ex);
                if (mapped.Reason == PreviewFailure.Unreadable)
                {
                    throw mapped;
                }

                return Build(b, StateOf(mapped.Reason), Detail(mapped.Reason), MediaCategory.Image, format);
            }

            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            {
                return Build(b, MediaAnalysisState.Damaged, "no-pixels", MediaCategory.Image, format);
            }

            b.Width ??= (int)decoder.OrientedPixelWidth;
            b.Height ??= (int)decoder.OrientedPixelHeight;
            var frames = (int)decoder.FrameCount;
            if ((long)decoder.PixelWidth * decoder.PixelHeight > _limits.MaxImageSourcePixels)
            {
                return Build(b, MediaAnalysisState.TooLarge, "pixels-over-limit", MediaCategory.Image, format, frames);
            }

            ulong? dhash = null, phash = null;
            try
            {
                var luma = await WicImaging.DecodeLumaAsync(decoder, PerceptualHash.Size, ct).ConfigureAwait(false);
                if (PerceptualHash.Compute(luma) is { } hashes)
                {
                    (dhash, phash) = hashes;
                }
                else
                {
                    b.Note(MediaIssues.NoFingerprint); // a flat picture: too little detail to compare
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = Guard.Map(ex);
                if (mapped.Reason == PreviewFailure.Unreadable)
                {
                    throw mapped;
                }

                // The header parsed but the pixels did not decode: damaged (facts kept, no fingerprint).
                b.Note(MediaIssues.NoFingerprint);
                return Build(b, mapped.Reason == PreviewFailure.NotSupported ? MediaAnalysisState.Unsupported : MediaAnalysisState.Damaged,
                    "pixels-not-decoded", MediaCategory.Image, format, frames);
            }

            return Build(b, MediaAnalysisState.Analyzed, null, MediaCategory.Image, format, frames) with { DifferenceHash = dhash, PerceptualHash = phash };
        }, FileTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MediaAnalysis> AnalyzeStreamAsync(PreviewSource source, FileTypeInfo type, MediaCategory category, string? format, CancellationToken cancellationToken)
    {
        var b = new MetadataBuilder();
        await Guard.RunAsync(async ct =>
        {
            await using var file = SafeFile.OpenRead(source.Path, sequential: false);
            try
            {
                var reader = new BoundedReader(file);
                if (type.Format == ContentFormat.IsoMedia)
                {
                    Mp4Metadata.Read(reader, b);
                }
                else
                {
                    AudioTags.Read(reader, type.Format, b);
                }
            }
            catch (EndOfStreamException)
            {
                b.Note(MediaIssues.TruncatedMetadata);
            }

            return true;
        }, FileTimeout, cancellationToken).ConfigureAwait(false);

        MediaFacts? technical = null;
        PreviewFailure? failure = null;
        try
        {
            technical = await Guard.RunAsync(ct => MediaPreviewProvider.ReadWithMediaFoundationAsync(source, type, ct), FileTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (PreviewException ex) when (ex.Reason is not (PreviewFailure.Unreadable or PreviewFailure.TimedOut))
        {
            failure = ex.Reason;
        }

        var hasTags = b.Title is not null || b.Artist is not null || b.Album is not null || b.Duration is not null || b.Taken is not null;
        MediaAnalysisState state;
        string? detail = null;
        if (technical is not null)
        {
            state = MediaAnalysisState.Analyzed;
        }
        else if (hasTags)
        {
            state = MediaAnalysisState.Analyzed;
            b.Note(MediaIssues.NoStreamFacts);
            detail = failure is { } f ? Detail(f) : null;
        }
        else
        {
            state = StateOf(failure ?? PreviewFailure.NotSupported);
            detail = Detail(failure ?? PreviewFailure.NotSupported);
        }

        var analysis = Build(b, state, detail, category, format);
        if (technical is null)
        {
            return analysis;
        }

        // Media Foundation reports the coded frame size; the container's rotation decides what is displayed.
        var (width, height) = (technical.Width, technical.Height);
        if (b.Rotation is 90 or 270 && width is not null && height is not null)
        {
            (width, height) = (height, width);
        }

        return analysis with
        {
            Duration = technical.Duration ?? analysis.Duration,
            Width = width ?? analysis.Width,
            Height = height ?? analysis.Height,
            FrameRate = technical.FrameRate,
            Bitrate = technical.Bitrate,
            SampleRate = technical.SampleRate ?? analysis.SampleRate,
            Channels = technical.AudioChannels ?? analysis.Channels,
            VideoCodec = MediaLimits.CleanText(technical.VideoCodec) ?? analysis.VideoCodec,
            AudioCodec = MediaLimits.CleanText(technical.AudioCodec) ?? analysis.AudioCodec,
            HasAudio = category == MediaCategory.Video ? technical.AudioCodec is not null || technical.AudioChannels is not null || b.HasAudioTrack == true : null,
        };
    }

    private static MediaAnalysis Build(MetadataBuilder b, MediaAnalysisState state, string? detail, MediaCategory category, string? format, int? frames = null) => new()
    {
        State = state,
        Detail = detail,
        Category = category,
        Format = format,
        Issues = b.Issues,
        Width = b.Width,
        Height = b.Height,
        Orientation = b.Orientation,
        Rotation = category == MediaCategory.Video ? b.Rotation : null,
        FrameCount = frames is > 1 ? frames : null,
        HasAlpha = b.HasAlpha,
        BitDepth = b.BitDepth,
        ColorProfile = b.ColorProfile,
        Duration = b.Duration,
        SampleRate = b.SampleRate,
        Channels = b.Channels,
        AudioCodec = b.AudioCodec,
        VideoCodec = b.VideoCodec,
        HasAudio = category == MediaCategory.Video ? b.HasAudioTrack : null,
        TakenLocal = b.Taken,
        TakenOffsetMinutes = b.TakenOffsetMinutes,
        TakenSource = b.TakenSource,
        CameraMake = b.CameraMake,
        CameraModel = b.CameraModel,
        Lens = b.Lens,
        ExposureSeconds = b.ExposureSeconds,
        FNumber = b.FNumber,
        Iso = b.Iso,
        FocalLengthMm = b.FocalLengthMm,
        FocalLength35mm = b.FocalLength35mm,
        Location = b.Location,
        Title = b.Title,
        Artist = b.Artist,
        Album = b.Album,
        Genre = b.Genre,
        Track = b.Track,
        TrackCount = b.TrackCount,
        Year = b.Year,
        HasCover = category == MediaCategory.Image ? null : b.HasCover ?? false,
        Keywords = b.Keywords.ToArray(),
    };

    private static MediaAnalysisState StateOf(PreviewFailure failure) => failure switch
    {
        PreviewFailure.NotSupported => MediaAnalysisState.Unsupported,
        PreviewFailure.TooLarge => MediaAnalysisState.TooLarge,
        PreviewFailure.TimedOut => MediaAnalysisState.TimedOut,
        _ => MediaAnalysisState.Damaged,
    };

    /// <summary>Path-free failure code shown to the user (localized by the UI) and kept in the record.</summary>
    private static string Detail(PreviewFailure failure) => failure switch
    {
        PreviewFailure.NotSupported => "no-decoder",
        PreviewFailure.TooLarge => "too-large",
        PreviewFailure.TimedOut => "timeout",
        PreviewFailure.PasswordRequired or PreviewFailure.PasswordIncorrect => "protected",
        _ => "not-decodable",
    };
}
