namespace ArchiveX.Application.Preview;

/// <summary>The kind of full preview a provider offers.</summary>
public enum PreviewKind
{
    /// <summary>No full preview: details and the "open with" action only.</summary>
    None = 0,
    Image,
    Pdf,
    Text,
    Media,
}

[Flags]
public enum PreviewCapabilities
{
    None = 0,
    Thumbnail = 1,
    FullPreview = 2,
    Facts = 4,
}

/// <summary>Options for opening a preview.</summary>
public sealed record PreviewOptions
{
    public static PreviewOptions Default { get; } = new();

    /// <summary>The user agreed to read an online-only cloud file (which downloads it).</summary>
    public bool AllowOnlineOnlyDownload { get; init; }

    /// <summary>PDF only. Kept in memory for this call; never logged or stored.</summary>
    public string? Password { get; init; }
}

/// <summary>
/// Opens one family of formats. Each provider declares the formats it supports; selection is by detected content
/// (<see cref="FileTypeInfo"/>), never by file name alone. Providers only read: they never write, rename or lock a
/// source file against other programs.
/// </summary>
public interface IPreviewProvider
{
    string Name { get; }

    PreviewKind Kind { get; }

    IReadOnlySet<ContentFormat> SupportedFormats { get; }

    PreviewCapabilities Capabilities { get; }

    bool CanHandle(FileTypeInfo type);

    /// <summary>Reads cheap facts (dimensions, duration, pages…). Returns <see cref="MediaFacts.Empty"/> when none.</summary>
    /// <exception cref="PreviewException">The content could not be read or decoded.</exception>
    Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken);

    /// <exception cref="PreviewException">The content could not be opened.</exception>
    Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken);
}

/// <summary>A provider that can also produce thumbnails.</summary>
public interface IThumbnailProvider
{
    bool CanCreateThumbnail(PreviewSource source, FileTypeInfo type);

    /// <summary>Creates an image whose longest edge is at most <paramref name="maxEdge"/>.</summary>
    /// <exception cref="PreviewException">The content could not be decoded.</exception>
    Task<RasterImage> CreateThumbnailAsync(PreviewSource source, FileTypeInfo type, int maxEdge, CancellationToken cancellationToken);
}

/// <summary>
/// An open preview. Holds at most one shared, read-only file handle (or none) and releases it on dispose.
/// Sessions are not thread-safe; use one from one caller at a time.
/// </summary>
public interface IPreviewSession : IAsyncDisposable
{
    PreviewKind Kind { get; }

    PreviewSource Source { get; }

    FileTypeInfo Type { get; }

    MediaFacts Facts { get; }
}

public interface IImagePreviewSession : IPreviewSession
{
    /// <summary>Displayed size of the original image (orientation applied).</summary>
    int PixelWidth { get; }

    int PixelHeight { get; }

    /// <summary>The decoded image, downsampled when the original exceeds the preview limits.</summary>
    RasterImage Image { get; }

    bool IsDownsampled { get; }

    /// <summary>True for animated images small enough to be played (see <see cref="PreviewLimits.MaxAnimationBytes"/>).</summary>
    bool CanAnimate { get; }

    /// <summary>The original bytes, for animated playback only (bounded by <see cref="PreviewLimits.MaxAnimationBytes"/>).</summary>
    Task<ReadOnlyMemory<byte>> ReadAnimationAsync(CancellationToken cancellationToken);
}

public interface IPdfPreviewSession : IPreviewSession
{
    int PageCount { get; }

    /// <summary>Page size at 100 % in device-independent pixels (1/96 inch), rotation applied.</summary>
    (double Width, double Height) GetPageSize(int pageIndex);

    /// <summary>Renders one page at <paramref name="scale"/> (1.0 = 96 DPI), clamped to the preview pixel budget.</summary>
    /// <exception cref="PreviewException">The page could not be rendered.</exception>
    Task<RasterImage> RenderPageAsync(int pageIndex, double scale, CancellationToken cancellationToken);
}

/// <summary>Programming or markup language used for read-only syntax coloring.</summary>
public enum TextLanguage
{
    Plain = 0,
    CSharp,
    JavaScript,
    TypeScript,
    Json,
    Xml,
    Html,
    Css,
    Python,
    Markdown,
    Ini,
    Yaml,
    PowerShell,
    Shell,
    Sql,
    Csv,
}

/// <summary>One display line. Very long lines are split into continuation lines.</summary>
public sealed record TextLine(int Number, string Text, bool IsContinuation)
{
    /// <summary>Opaque tokenizer state at the start of this line (block comments etc. spanning lines).</summary>
    public int SyntaxState { get; init; }
}

public interface ITextPreviewSession : IPreviewSession
{
    string EncodingName { get; }

    /// <summary>True when the encoding could not be determined and the system code page was used.</summary>
    bool EncodingIsFallback { get; }

    TextLanguage Language { get; }

    /// <summary>Lines loaded so far.</summary>
    IReadOnlyList<TextLine> Lines { get; }

    long BytesLoaded { get; }

    long TotalBytes { get; }

    /// <summary>The whole file has been loaded.</summary>
    bool IsComplete { get; }

    /// <summary>More text exists but the in-memory limit was reached.</summary>
    bool LimitReached { get; }

    /// <summary>Loads the next chunk. Returns the number of lines added (0 at the end or at the limit).</summary>
    Task<int> LoadMoreAsync(CancellationToken cancellationToken);
}

public interface IMediaPreviewSession : IPreviewSession
{
    /// <summary>A frame or cover image when Windows can produce one; null otherwise.</summary>
    RasterImage? Poster { get; }

    /// <summary>True when the content is audio or video Windows reported as playable.</summary>
    bool IsPlayable { get; }

    /// <summary>Opens a new read-only stream over the content for playback. The caller disposes it.</summary>
    Stream OpenPlaybackStream();
}

/// <summary>Result of <see cref="IPreviewService.OpenAsync"/>.</summary>
public enum PreviewOpenStatus
{
    Opened = 0,

    /// <summary>The item cannot be read now (see <see cref="PreviewOpenResult.SourceStatus"/>).</summary>
    SourceUnavailable,

    /// <summary>Online-only cloud file: opening it would download it. Ask first, then pass <see cref="PreviewOptions.AllowOnlineOnlyDownload"/>.</summary>
    NeedsDownloadConsent,

    /// <summary>No provider supports the content; show details and "open with" only.</summary>
    NotSupported,

    /// <summary>A provider tried and failed (see <see cref="PreviewOpenResult.Failure"/>).</summary>
    Failed,
}

public sealed record PreviewOpenResult(PreviewOpenStatus Status, IPreviewSession? Session)
{
    public SourceStatus SourceStatus { get; init; }

    public PreviewFailure? Failure { get; init; }

    public FileTypeInfo Type { get; init; } = FileTypeInfo.Unknown;

    public PreviewSource? Source { get; init; }

    public string? Message { get; init; }
}

/// <summary>What the details pane shows about an item's content.</summary>
public sealed record ItemPreviewInfo
{
    public required SourceResolution Resolution { get; init; }

    public FileTypeInfo Type { get; init; } = FileTypeInfo.Unknown;

    /// <summary>The full preview available for this content (<see cref="PreviewKind.None"/> if none).</summary>
    public PreviewKind Capability { get; init; }

    /// <summary>Facts read from the file just now (null when the file could not be read).</summary>
    public MediaFacts? CurrentFacts { get; init; }

    /// <summary>Facts recorded earlier (may describe an older version of the file; compare identities).</summary>
    public RecordedMediaFacts? RecordedFacts { get; init; }

    /// <summary>Why facts could not be read, when they could not.</summary>
    public PreviewFailure? FactsFailure { get; init; }
}

/// <summary>Single entry point for previews of managed and referenced items alike.</summary>
public interface IPreviewService
{
    /// <summary>Resolves the item, detects its content type and reads cheap facts (recording them for offline use).</summary>
    Task<ItemPreviewInfo> DescribeAsync(Guid itemId, CancellationToken cancellationToken = default);

    Task<PreviewOpenResult> OpenAsync(Guid itemId, PreviewOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Path that can be handed to the default Windows application. Referenced: the original file. Managed: a fresh
    /// read-only temporary copy named like the item (the vault blob itself is never exposed).
    /// </summary>
    /// <exception cref="PreviewException">No readable copy exists or the copy failed.</exception>
    Task<string> PrepareExternalOpenAsync(Guid itemId, CancellationToken cancellationToken = default);
}
