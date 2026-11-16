namespace ArchiveX.Domain.Search;

/// <summary>
/// Coarse file type used for filtering. Derived from the lowercase extension only; ArchiveX never
/// opens a file to decide its kind. Values are persisted in smart collection filters and must not change.
/// </summary>
public enum FileKind
{
    /// <summary>Any extension not listed for another kind (including no extension).</summary>
    Other = 0,
    Image = 1,
    Video = 2,
    Audio = 3,
    Document = 4,
    Archive = 5,
}

public static class FileKinds
{
    private static readonly Dictionary<FileKind, string[]> Extensions = new()
    {
        [FileKind.Image] = ["jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "webp", "heic", "heif", "raw", "cr2", "nef", "arw", "dng", "svg", "ico", "psd"],
        [FileKind.Video] = ["mp4", "mov", "avi", "mkv", "wmv", "webm", "m4v", "mpg", "mpeg", "3gp", "mts", "flv"],
        [FileKind.Audio] = ["mp3", "wav", "flac", "aac", "m4a", "ogg", "opus", "wma", "aiff", "mid", "midi"],
        [FileKind.Document] = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "rtf", "txt", "md", "csv", "epub", "pages", "numbers", "key", "xps"],
        [FileKind.Archive] = ["zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso", "cab", "tgz"],
    };

    private static readonly Dictionary<string, FileKind> ByExtension =
        Extensions.SelectMany(kv => kv.Value.Select(ext => (ext, kv.Key))).ToDictionary(p => p.ext, p => p.Key, StringComparer.Ordinal);

    /// <summary>Lowercase extensions (without dot) that belong to <paramref name="kind"/>; empty for <see cref="FileKind.Other"/>.</summary>
    public static IReadOnlyList<string> ExtensionsOf(FileKind kind) =>
        Extensions.TryGetValue(kind, out var list) ? list : [];

    /// <summary>Every extension that belongs to a named kind (used to define <see cref="FileKind.Other"/>).</summary>
    public static IEnumerable<string> AllKnownExtensions => ByExtension.Keys;

    public static FileKind Of(string? extension) =>
        extension is not null && ByExtension.TryGetValue(extension.ToLowerInvariant(), out var kind) ? kind : FileKind.Other;
}
