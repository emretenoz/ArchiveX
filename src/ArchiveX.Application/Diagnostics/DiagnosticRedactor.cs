using System.Text.RegularExpressions;

namespace ArchiveX.Application.Diagnostics;

/// <summary>
/// Removes identifying and secret data from diagnostic text. By default every absolute path is replaced: known roots by
/// stable placeholders (<c>&lt;data&gt;</c>, <c>&lt;vault&gt;</c>, <c>&lt;source-1&gt;</c>, <c>%USERPROFILE%</c>), any other path by
/// <c>&lt;path&gt;</c>, and the Windows user name by <c>&lt;user&gt;</c>. Secret-looking assignments (password, token, API key,
/// authorization headers) are always masked, even when the user opted in to absolute paths.
/// </summary>
public sealed partial class DiagnosticRedactor
{
    private readonly (string Root, string Placeholder)[] _roots;
    private readonly string? _userName;

    public DiagnosticRedactor(IEnumerable<(string Root, string Placeholder)> knownRoots, bool includeAbsolutePaths, string? userName)
    {
        ArgumentNullException.ThrowIfNull(knownRoots);
        IncludeAbsolutePaths = includeAbsolutePaths;
        _roots = knownRoots
            .Where(r => !string.IsNullOrWhiteSpace(r.Root))
            .Select(r => (Path.TrimEndingDirectorySeparator(r.Root), r.Placeholder))
            .OrderByDescending(r => r.Item1.Length)
            .ToArray();
        _userName = string.IsNullOrWhiteSpace(userName) || userName.Length < 2 ? null : userName;
    }

    public bool IncludeAbsolutePaths { get; }

    public string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Authorization headers carry the credential after a scheme ("Bearer x", "Basic y"): mask the whole value first.
        var result = AuthorizationHeader().Replace(text, m => m.Groups["key"].Value + m.Groups["sep"].Value + "<redacted>");
        result = Bearer().Replace(result, "Bearer <redacted>");
        result = Secrets().Replace(result, m => m.Value.EndsWith("<redacted>", StringComparison.Ordinal)
            ? m.Value
            : m.Groups["key"].Value + m.Groups["sep"].Value + "<redacted>");
        if (IncludeAbsolutePaths)
        {
            return result;
        }

        foreach (var (root, placeholder) in _roots)
        {
            result = result.Replace(root, placeholder, StringComparison.OrdinalIgnoreCase);
        }

        result = DrivePath().Replace(result, "<path>");
        result = UncPath().Replace(result, "<path>");
        if (_userName is not null)
        {
            result = Regex.Replace(result, @"\b" + Regex.Escape(_userName) + @"\b", "<user>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        return result;
    }

    /// <summary>A path for the report: its placeholder form, or the path itself when absolute paths were opted in.</summary>
    public string RedactPath(string? path) => Redact(path);

    // key = value / key: value / "key":"value" for common secret names.
    [GeneratedRegex(@"(?<key>(?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|authorization|cookie)""?)(?<sep>\s*[:=]\s*""?)[^\s"";,&]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Secrets();

    [GeneratedRegex(@"Bearer\s+(?!<redacted>)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?<key>(?:proxy-)?authorization""?)(?<sep>\s*[:=]\s*""?)[^\r\n""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AuthorizationHeader();

    // C:\anything up to a quote, angle bracket, pipe or line end (paths may contain spaces, so they end at those).
    [GeneratedRegex(@"(?<![<\w])[A-Za-z]:\\[^""'<>|\r\n\t]*", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DrivePath();

    [GeneratedRegex(@"\\\\[^\\\s""'<>|]+\\[^""'<>|\r\n\t]*", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UncPath();
}
