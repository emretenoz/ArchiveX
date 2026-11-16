using System.IO.Enumeration;

namespace ArchiveX.Indexing.Scanning;

/// <summary>Matches file and folder names against simple wildcard patterns (<c>*</c>, <c>?</c>), case-insensitively.</summary>
public sealed class ExclusionMatcher
{
    /// <summary>System and temporary files that are never worth indexing.</summary>
    public static readonly IReadOnlyList<string> Defaults =
    [
        "$RECYCLE.BIN",
        "System Volume Information",
        "Thumbs.db",
        "desktop.ini",
        ".DS_Store",
        "~$*",
        "*.tmp",
    ];

    private readonly string[] _patterns;

    public ExclusionMatcher(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        _patterns = patterns.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool IsExcluded(string name)
    {
        foreach (var pattern in _patterns)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true))
            {
                return true;
            }
        }

        return false;
    }
}
