using System.Text.RegularExpressions;

namespace ArchiveX.Application.Diagnostics;

/// <summary>
/// Removes identifying and secret data from diagnostic text. By default every absolute path is replaced: known roots by
/// stable placeholders (<c>&lt;data&gt;</c>, <c>&lt;vault&gt;</c>, <c>&lt;source-1&gt;</c>, <c>%USERPROFILE%</c>), any other path by
/// <c>&lt;path&gt;</c>, and the Windows user name by <c>&lt;user&gt;</c>. Secret-looking assignments (password, token, API key,
/// authorization headers) are always masked, even when the user opted in to absolute paths.
/// <para>
/// Phase 9 (ADR-068): what follows a placeholder is not kept verbatim. Below a referenced folder everything becomes
/// <c>&lt;path&gt;</c>; below the user profile only the standard folder names (Desktop, Documents…) are kept; below the data and
/// vault folders only ArchiveX's own layout names (logs, library, blobs, staging…) are kept — so file and folder names
/// chosen by the user never appear in a redacted report. SHA-256 values become <c>&lt;hash&gt;</c>, and drive paths written
/// with forward slashes or as <c>file:</c> URIs are removed too. If a pattern ever times out, the whole text is withheld.
/// </para>
/// </summary>
public sealed partial class DiagnosticRedactor
{
    public const string Withheld = "<redacted: text withheld>";

    private static readonly HashSet<string> ProfileFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos", "OneDrive", "AppData", "Local", "LocalLow", "Roaming",
        "Temp", "Favorites", "Links", "Saved Games", "Searches", "Contacts", "3D Objects",
    };

    private static readonly HashSet<string> LayoutNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "logs", "library", "backups", "preserved", "vault", "blobs", "staging", "quarantine", "cache", "thumbnails", "open",
        "settings.json", "settings.json.bak", "archivex-data.json", "archivex-data.json.bak", "restore-pending.json", "restore-outcome.json",
    };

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

        try
        {
            return RedactCore(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return Withheld; // never let unusual text through unredacted
        }
    }

    /// <summary>A path for the report: its placeholder form, or the path itself when absolute paths were opted in.</summary>
    public string RedactPath(string? path) => Redact(path);

    private string RedactCore(string text)
    {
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

        result = FileUri().Replace(result, "<path>");
        foreach (var (root, placeholder) in _roots)
        {
            result = result.Replace(root, placeholder, StringComparison.OrdinalIgnoreCase);
            result = result.Replace(root.Replace('\\', '/'), placeholder, StringComparison.OrdinalIgnoreCase);
        }

        result = BelowPlaceholder().Replace(result, m => m.Groups["ph"].Value + Collapse(m.Groups["ph"].Value, m.Groups["rest"].Value));
        result = DrivePath().Replace(result, "<path>");
        result = ForwardDrivePath().Replace(result, "<path>");
        result = UncPath().Replace(result, "<path>");

        // Check #2 (CHECK2-030): absolute paths were the only form removed. Relative paths ("Belgeler\rapor.pdf") and file names in
        // quotes (exception texts such as "Could not find file 'tatil.jpg'") carry the same personal names; ArchiveX's own layout
        // names stay, so reports remain useful.
        result = RelativePath().Replace(result, m => IsLayoutName(m.Value) ? m.Value : "<path>");
        result = QuotedFileName().Replace(result, m => IsLayoutName(m.Groups["name"].Value) ? m.Value : m.Groups["q"].Value + "<file>" + m.Groups["q"].Value);
        if (_userName is not null)
        {
            result = Regex.Replace(result, @"\b" + Regex.Escape(_userName) + @"\b", "<user>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        return Sha256().Replace(result, "<hash>");
    }

    /// <summary>Keeps the components below a placeholder that are known not to be personal; the rest becomes <c>&lt;path&gt;</c>.</summary>
    private static string Collapse(string placeholder, string rest)
    {
        var separator = rest[0];
        var components = rest[1..].Split(['\\', '/']);
        var kept = new List<string>();
        for (var i = 0; i < components.Length; i++)
        {
            var component = components[i];
            var token = component;
            var space = component.IndexOf(' ', StringComparison.Ordinal);
            var isLast = i == components.Length - 1;
            if (isLast && space > 0 && IsKnown(placeholder, component[..space]))
            {
                // "<data>\logs could not be opened": the words after a known last component are the sentence, not a path.
                kept.Add(component);
                return separator + string.Join(separator, kept);
            }

            if (component.Length == 0 && isLast)
            {
                kept.Add(component);
                break;
            }

            if (!IsKnown(placeholder, token))
            {
                kept.Add("<path>");
                return separator + string.Join(separator, kept);
            }

            kept.Add(component);
        }

        return separator + string.Join(separator, kept);
    }

    private static bool IsKnown(string placeholder, string component)
    {
        if (placeholder.StartsWith("<source-", StringComparison.Ordinal))
        {
            return false; // everything below a referenced folder was named by the user
        }

        if (placeholder == "%USERPROFILE%")
        {
            return ProfileFolders.Contains(component);
        }

        // <data>, <data>\logs, <vault>: ArchiveX's own layout and generated names only.
        return LayoutNames.Contains(component) || GeneratedName().IsMatch(component);
    }

    // key = value / key: value / "key":"value" for common secret names.
    [GeneratedRegex(@"(?<key>(?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|authorization|cookie)""?)(?<sep>\s*[:=]\s*""?)[^\s"";,&]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Secrets();

    [GeneratedRegex(@"Bearer\s+(?!<redacted>)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?<key>(?:proxy-)?authorization""?)(?<sep>\s*[:=]\s*""?)[^\r\n""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AuthorizationHeader();

    // Path tails end at a double quote, angle bracket, pipe or line end, and at an apostrophe only when it closes a quote
    // (followed by a space, punctuation or the end): "Ayşe'nin notları" is one folder name, 'C:\x\y.txt' is a quoted path.
    // An apostrophe followed by a space can also be part of a name ("Kids' party\img.jpg"): it only closes the quote when no
    // path separator follows before the next quote, the end of the line or the start of another path (a drive colon or a
    // %USERPROFILE% placeholder). Where that is ambiguous the tail runs on, which removes too much rather than too little.
    private const string Tail = @"(?:[^""'<>|\r\n\t]|'(?=[^\s.,;:!?)\]'""])|'(?=[^'""<>|\r\n\t:%]*[\\/]))*";

    // A placeholder followed by a path tail.
    [GeneratedRegex(@"(?<ph><data>|<vault>|<source-\d+>|%USERPROFILE%)(?<rest>[\\/]" + Tail + ")", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BelowPlaceholder();

    // Names ArchiveX generates: archivex*.db/.log/.json, 2-hex buckets, 32-hex GUIDs (+ .partial), 64-hex hashes, restore folders.
    [GeneratedRegex(@"^(?:archivex[A-Za-z0-9._-]*|[0-9a-f]{2}|[0-9a-f]{32}(?:\.partial)?|[0-9a-f]{64}(?:\.axt)?|before-restore-[0-9TZ-]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex GeneratedName();

    // C:\anything up to a quote, angle bracket, pipe or line end (paths may contain spaces, so they end at those).
    [GeneratedRegex(@"(?<![<\w])[A-Za-z]:\\" + Tail, RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DrivePath();

    [GeneratedRegex(@"(?<![<\w/])[A-Za-z]:/" + Tail, RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ForwardDrivePath();

    [GeneratedRegex(@"file:/{2,3}[^\s""'<>|]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FileUri();

    [GeneratedRegex(@"\\\\[^\\\s""'<>|]+\\" + Tail, RegexOptions.CultureInvariant, 1000)]
    private static partial Regex UncPath();

    /// <summary>Two or more path components joined by '\' or '/', the last with an extension; not continuing a placeholder or path.</summary>
    [GeneratedRegex(@"(?<![\w<>%\\/.:-])(?:[^\s\\/:*?""<>|']+[\\/])+[^\s\\/:*?""<>|']*\.[A-Za-z][A-Za-z0-9]{0,7}\b", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RelativePath();

    /// <summary>A file name with an extension inside single or double quotes.</summary>
    [GeneratedRegex(@"(?<q>['""])(?<name>[^'""\\/\r\n<>]{1,255}\.[A-Za-z][A-Za-z0-9]{0,7})\k<q>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex QuotedFileName();

    private static bool IsLayoutName(string text)
    {
        var name = text.Replace('/', '\\').Split('\\')[^1];
        return LayoutNames.Contains(name) || GeneratedName().IsMatch(name);
    }

    [GeneratedRegex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Sha256();
}
