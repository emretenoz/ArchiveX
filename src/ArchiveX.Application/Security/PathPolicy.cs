using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Security;

/// <summary>Why <see cref="PathPolicy"/> refused a path.</summary>
public enum PathProblem
{
    None = 0,
    Empty,
    NotAbsolute,
    InvalidCharacter,
    DevicePath,
    AlternateDataStream,
    ReservedName,
    TrailingDotOrSpace,
    TraversalComponent,
    TooLong,
}

/// <summary>Result of <see cref="PathPolicy.Check"/>: the canonical form, or the reason the path was refused.</summary>
public readonly record struct PathCheck(string? FullPath, PathProblem Problem, string? Component)
{
    public bool IsValid => Problem == PathProblem.None;
}

/// <summary>A path was refused by <see cref="PathPolicy"/> or an owned-directory check.</summary>
public sealed class UnsafePathException : IOException
{
    public UnsafePathException(string message, PathProblem problem = PathProblem.None)
        : base(message) => Problem = problem;

    public UnsafePathException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public UnsafePathException()
    {
    }

    public UnsafePathException(string message)
        : base(message)
    {
    }

    public PathProblem Problem { get; }
}

/// <summary>
/// The one set of lexical rules for paths that come from outside ArchiveX (pickers, the catalog, journals, markers).
/// A path is accepted only when it is an ordinary Win32 file-system path:
/// <list type="bullet">
/// <item>absolute (<c>C:\…</c> or <c>\\server\share\…</c>); <c>\\?\C:\</c> and <c>\\?\UNC\</c> are folded to that form;</item>
/// <item>not in the device namespace (<c>\\.\</c>, <c>\\?\GLOBALROOT</c>, <c>\\?\Volume{…}</c>, <c>\??\</c>);</item>
/// <item>no alternate data stream (<c>file:stream</c>), wildcard, control or invalid character;</item>
/// <item>no reserved device name as a component (<c>CON</c>, <c>NUL</c>, <c>COM1</c>, <c>LPT¹</c>, <c>CONIN$</c>…, with or
/// without an extension), no component ending in a dot or space (Win32 would silently strip it), and no <c>.</c>/<c>..</c>
/// component left after the caller's own text (traversal is refused, not resolved);</item>
/// <item>at most <see cref="MaxPathLength"/> characters.</item>
/// </list>
/// These are lexical rules only. They cannot see links, 8.3 short names or a component swapped after the check; operations
/// that write or delete use <see cref="OwnedDirectory"/>, which re-checks by handle.
/// </summary>
public static class PathPolicy
{
    /// <summary>Longest path Windows accepts (UNICODE_STRING limit, in characters).</summary>
    public const int MaxPathLength = 32_767;

    /// <summary>Longest single component NTFS accepts.</summary>
    public const int MaxComponentLength = 255;

    private const string LongPrefix = @"\\?\";
    private const string LongUncPrefix = @"\\?\UNC\";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>Checks <paramref name="path"/> and returns its canonical full form (no long-path prefix).</summary>
    /// <summary>\\.\ or \??\ at the start, with '/' and '\' treated alike.</summary>
    private static bool IsDevicePrefix(string p)
    {
        var probe = p.Replace('/', '\\');
        return probe.StartsWith(@"\\.\", StringComparison.Ordinal) || probe.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    /// <summary>Removes ASCII white space (space, tab, CR, LF) at both ends; Unicode spaces are part of a name.</summary>
    internal static string TrimAsciiSpace(string text) => text.Trim(' ', '\t', '\r', '\n');

    public static PathCheck Check(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Fail(PathProblem.Empty);
        }

        // Check #2 (CHECK2-022): only ASCII white space around a pasted path is removed. string.Trim() also removed U+00A0 and other
        // Unicode spaces, which Windows keeps in file names, so a name ending in U+00A0 was folded onto its neighbour.
        var p = TrimAsciiSpace(path);
        if (p.Length == 0)
        {
            return Fail(PathProblem.Empty);
        }

        if (p.Length > MaxPathLength)
        {
            return Fail(PathProblem.TooLong);
        }

        // Check #2 (CHECK2-021): Windows treats '/' and '\' alike, so the device-namespace prefixes are recognised in any mix of
        // separators, and again after a \\?\UNC\ prefix (\\?\UNC\.\GLOBALROOT is \\.\GLOBALROOT).
        if (IsDevicePrefix(p))
        {
            return Fail(PathProblem.DevicePath);
        }

        if (p.Replace('/', '\\').StartsWith(LongUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            p = @"\\" + p[LongUncPrefix.Length..];
            if (IsDevicePrefix(p) || p.Replace('/', '\\').StartsWith(LongPrefix, StringComparison.Ordinal))
            {
                return Fail(PathProblem.DevicePath);
            }
        }
        else if (p.Replace('/', '\\').StartsWith(LongPrefix, StringComparison.Ordinal))
        {
            p = p[LongPrefix.Length..];
            // Only a drive-letter path may follow the prefix; GLOBALROOT, Volume{GUID} and friends are device paths.
            if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\')
            {
                return Fail(PathProblem.DevicePath);
            }
        }

        foreach (var c in p)
        {
            if (c < 0x20 || c is '"' or '<' or '>' or '|' or '*' or '?' || (c >= 0x7F && c <= 0x9F))
            {
                return Fail(PathProblem.InvalidCharacter);
            }
        }

        if (!Path.IsPathFullyQualified(p))
        {
            return Fail(PathProblem.NotAbsolute);
        }

        // Drive paths: the only colon allowed is the one after the drive letter. UNC paths: none at all.
        var isUnc = p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal);
        var colon = p.IndexOf(':', isUnc ? 0 : 2);
        if (colon >= 0)
        {
            return Fail(PathProblem.AlternateDataStream);
        }

        var root = Path.GetPathRoot(p) ?? string.Empty;
        foreach (var component in p[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (component is "." or "..")
            {
                return Fail(PathProblem.TraversalComponent, component);
            }

            var problem = CheckComponent(component);
            if (problem != PathProblem.None)
            {
                return Fail(problem, component);
            }
        }

        string full;
        try
        {
            full = Path.GetFullPath(p);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Fail(PathProblem.InvalidCharacter);
        }

        return full.Length > MaxPathLength ? Fail(PathProblem.TooLong) : new PathCheck(full, PathProblem.None, null);
    }

    /// <summary>Canonical full path, or <see cref="UnsafePathException"/> naming the problem.</summary>
    public static string Require(string? path, string what = "path")
    {
        var check = Check(path);
        return check.IsValid ? check.FullPath! : throw new UnsafePathException(Describe(check, what), check.Problem);
    }

    /// <summary>True for a single file or folder name that is safe to create: no separator, stream, traversal or device name.</summary>
    public static bool IsSafeName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name is not "." and not ".."
        && name.IndexOfAny(['\\', '/', ':']) < 0
        && name.All(c => c >= 0x20 && c is not '"' and not '<' and not '>' and not '|' and not '*' and not '?' && (c < 0x7F || c > 0x9F))
        && CheckComponent(name) == PathProblem.None;

    /// <summary>True when the component (with or without extension) is a reserved DOS device name.</summary>
    public static bool IsReservedName(string component)
    {
        ArgumentNullException.ThrowIfNull(component);
        var stem = component;
        var dot = stem.IndexOf('.', StringComparison.Ordinal);
        if (dot >= 0)
        {
            stem = stem[..dot];
        }

        return ReservedNames.Contains(stem.TrimEnd(' '));
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is <paramref name="root"/> or lies below it, compared component by component
    /// and case-insensitively (never a raw string prefix: <c>C:\Vault2</c> is not inside <c>C:\Vault</c>). Lexical only.
    /// </summary>
    public static bool IsWithin(string root, string candidate, bool allowEqual = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidate);
        var r = PathKey.From(root);
        var c = PathKey.From(candidate);
        if (string.Equals(r, c, StringComparison.Ordinal))
        {
            return allowEqual;
        }

        var prefix = r.EndsWith('\\') ? r : r + "\\";
        return c.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>True when either path is the other or contains it (lexically).</summary>
    public static bool Overlaps(string a, string b) => IsWithin(a, b) || IsWithin(b, a);

    /// <summary>A short, user-facing reason for a refused path.</summary>
    public static string Describe(PathCheck check, string what = "path") => check.Problem switch
    {
        PathProblem.Empty => $"The {what} is empty.",
        PathProblem.NotAbsolute => $"The {what} must be an absolute path.",
        PathProblem.InvalidCharacter => $"The {what} contains characters Windows does not allow in file names.",
        PathProblem.DevicePath => $"The {what} is a device path (\\\\.\\ or \\\\?\\GLOBALROOT); only ordinary drive or network paths are accepted.",
        PathProblem.AlternateDataStream => $"The {what} names an alternate data stream (a ':' after the drive), which ArchiveX does not use.",
        PathProblem.ReservedName => $"The {what} contains the reserved device name '{check.Component}'.",
        PathProblem.TrailingDotOrSpace => $"The {what} contains a name ending in a dot or space ('{check.Component}'), which Windows would silently change.",
        PathProblem.TraversalComponent => $"The {what} contains a '{check.Component}' component; relative steps are not accepted.",
        PathProblem.TooLong => $"The {what} is longer than {MaxPathLength} characters.",
        _ => $"The {what} is valid.",
    };

    private static PathProblem CheckComponent(string component)
    {
        if (component.Length > MaxComponentLength)
        {
            return PathProblem.TooLong;
        }

        if (component.EndsWith('.') || component.EndsWith(' '))
        {
            return PathProblem.TrailingDotOrSpace;
        }

        return IsReservedName(component) ? PathProblem.ReservedName : PathProblem.None;
    }

    private static PathCheck Fail(PathProblem problem, string? component = null) => new(null, problem, component);
}
