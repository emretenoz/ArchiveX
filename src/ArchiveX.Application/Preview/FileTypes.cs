namespace ArchiveX.Application.Preview;

/// <summary>Concrete content format recognized from a file's bytes (not from its name).</summary>
public enum ContentFormat
{
    Unknown = 0,
    Empty,
    Jpeg,
    Png,
    Gif,
    Bmp,
    Webp,
    Tiff,
    Ico,
    Heif,
    Pdf,
    Text,
    Mp3,
    Wav,
    Flac,
    Ogg,

    /// <summary>ISO base media (MP4, MOV, M4A, M4V, 3GP); see <see cref="FileTypeInfo.Category"/> for audio vs. video.</summary>
    IsoMedia,

    /// <summary>Matroska / WebM.</summary>
    Matroska,
    Avi,

    /// <summary>Windows Media (WMV, WMA).</summary>
    Asf,
    Zip,
    Rar,
    SevenZip,
    Gzip,

    /// <summary>Windows executable or library (PE). Never previewed.</summary>
    Executable,
}

/// <summary>Coarse family of a <see cref="ContentFormat"/>, used to choose a preview provider.</summary>
public enum ContentCategory
{
    Unknown = 0,
    Empty,
    Image,
    Pdf,
    Text,
    Audio,
    Video,
    Archive,
    Executable,
}

/// <summary>What the format decision was based on.</summary>
public enum DetectionBasis
{
    /// <summary>Nothing could be read (the file was not available).</summary>
    None = 0,

    /// <summary>A binary signature ("magic number") in the file header.</summary>
    Signature,

    /// <summary>The header contained no signature but decoded as text.</summary>
    TextContent,
}

/// <summary>Result of content-based type detection.</summary>
public sealed record FileTypeInfo(ContentFormat Format, ContentCategory Category, DetectionBasis Basis, string MimeType)
{
    public static FileTypeInfo Unknown { get; } = new(ContentFormat.Unknown, ContentCategory.Unknown, DetectionBasis.None, "application/octet-stream");

    /// <summary>
    /// True when the file name's extension does not fit the detected content (for example a PNG named
    /// <c>.jpg</c>, or an executable named <c>.txt</c>). The content always wins.
    /// </summary>
    public bool ExtensionMismatch { get; init; }

    /// <summary>Text only: the encoding the header suggests (for example <c>utf-8</c>); null when unknown.</summary>
    public string? TextEncodingHint { get; init; }
}

/// <summary>Detects file formats from content. Reads a few kilobytes from the start of the file, never writes.</summary>
public interface IFileTypeDetector
{
    /// <param name="path">File to inspect (opened read-only, sharing read/write/delete with other programs).</param>
    /// <param name="extension">Lowercase extension of the item's name, used only to report mismatches and choose text dialects.</param>
    /// <exception cref="IOException">The file could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access was denied.</exception>
    Task<FileTypeInfo> DetectAsync(string path, string extension, CancellationToken cancellationToken = default);

    /// <summary>Detects from bytes already in memory (the first bytes of a file).</summary>
    FileTypeInfo Detect(ReadOnlySpan<byte> header, string extension, long fileLength);
}
