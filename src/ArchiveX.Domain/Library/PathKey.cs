using System.Globalization;

namespace ArchiveX.Domain.Library;

/// <summary>
/// Comparison key for Windows paths: absolute, without the long-path prefix or a trailing separator,
/// forward slashes converted, upper-cased invariantly (Windows file systems are case-insensitive).
/// The key is only used for matching; the user-visible path keeps its original casing.
/// </summary>
public static class PathKey
{
    private const string LongPrefix = @"\\?\";
    private const string LongUncPrefix = @"\\?\UNC\";

    public static string From(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // Check #2 (CHECK2-022): only ASCII white space is trimmed; U+00A0 and other Unicode spaces are part of a Windows file name.
        var p = path.Trim(' ', '\t', '\r', '\n').Replace('/', '\\');
        if (p.StartsWith(LongUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            p = @"\\" + p[LongUncPrefix.Length..];
        }
        else if (p.StartsWith(LongPrefix, StringComparison.Ordinal))
        {
            p = p[LongPrefix.Length..];
        }

        if (!System.IO.Path.IsPathFullyQualified(p))
        {
            throw new ArgumentException("Path must be absolute.", nameof(path));
        }

        p = System.IO.Path.GetFullPath(p);
        var root = System.IO.Path.GetPathRoot(p) ?? string.Empty;
        if (p.Length > root.Length)
        {
            p = p.TrimEnd('\\');
        }

        return p.ToUpper(CultureInfo.InvariantCulture);
    }
}
