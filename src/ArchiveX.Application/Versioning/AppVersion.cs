using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace ArchiveX.Application.Versioning;

/// <summary>
/// An ArchiveX release version: <c>Major.Minor.Patch[-prerelease][+build]</c> (SemVer 2.0 subset).
/// Each numeric part is limited to 0..65535 so every version maps onto an MSIX package version
/// (<c>Major.Minor.Patch.Revision</c>). Build metadata (after '+') is informational and ignored by comparisons.
/// Precedence follows SemVer: <c>0.1.0-preview &lt; 0.1.0 &lt; 0.1.1-preview</c>.
/// </summary>
public sealed partial class AppVersion : IComparable<AppVersion>, IEquatable<AppVersion>
{
    public const int MaxPart = 65535;

    private AppVersion(int major, int minor, int patch, string? preRelease, string? build)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = string.IsNullOrEmpty(preRelease) ? null : preRelease;
        Build = string.IsNullOrEmpty(build) ? null : build;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    /// <summary>Pre-release label such as <c>preview</c> or <c>rc.1</c>; null for a final release.</summary>
    public string? PreRelease { get; }

    /// <summary>Build metadata such as a commit id; never affects ordering.</summary>
    public string? Build { get; }

    public bool IsPreRelease => PreRelease is not null;

    public static AppVersion Create(int major, int minor, int patch, string? preRelease = null, string? build = null)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}")
            + (string.IsNullOrEmpty(preRelease) ? string.Empty : "-" + preRelease)
            + (string.IsNullOrEmpty(build) ? string.Empty : "+" + build);
        return Parse(text);
    }

    public static AppVersion Parse(string text) =>
        TryParse(text, out var version, out var error) ? version : throw new FormatException(error);

    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out AppVersion? version) =>
        TryParse(text, out version, out _);

    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out AppVersion? version, out string error)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "A version is required.";
            return false;
        }

        var match = Pattern().Match(text);
        if (!match.Success)
        {
            error = $"'{text}' is not a valid ArchiveX version (expected Major.Minor.Patch[-prerelease][+build]).";
            return false;
        }

        if (!TryPart(match.Groups["major"].Value, out var major) || !TryPart(match.Groups["minor"].Value, out var minor) ||
            !TryPart(match.Groups["patch"].Value, out var patch))
        {
            error = $"'{text}': each numeric part must be between 0 and {MaxPart} (MSIX package version limit).";
            return false;
        }

        var pre = match.Groups["pre"].Success ? match.Groups["pre"].Value : null;
        if (pre is not null && pre.Split('.').Any(id => id.Length > 1 && id[0] == '0' && id.All(char.IsAsciiDigit)))
        {
            error = $"'{text}': numeric pre-release identifiers must not have leading zeros.";
            return false;
        }

        version = new AppVersion(major, minor, patch, pre, match.Groups["build"].Success ? match.Groups["build"].Value : null);
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// The four-part MSIX package version. The pre-release label cannot be expressed in MSIX; <paramref name="revision"/>
    /// distinguishes rebuilt packages of the same Major.Minor.Patch (release policy: docs/RELEASE.md).
    /// </summary>
    public Version ToPackageVersion(int revision = 0)
    {
        if (revision is < 0 or > MaxPart)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, $"The package revision must be between 0 and {MaxPart}.");
        }

        return new Version(Major, Minor, Patch, revision);
    }

    /// <summary>Major.Minor.Patch[-prerelease] without build metadata.</summary>
    public string ToDisplayString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}") + (PreRelease is null ? string.Empty : "-" + PreRelease);

    public override string ToString() => ToDisplayString() + (Build is null ? string.Empty : "+" + Build);

    public int CompareTo(AppVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var c = Major.CompareTo(other.Major);
        if (c == 0)
        {
            c = Minor.CompareTo(other.Minor);
        }

        if (c == 0)
        {
            c = Patch.CompareTo(other.Patch);
        }

        return c != 0 ? c : ComparePreRelease(PreRelease, other.PreRelease);
    }

    public bool Equals(AppVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is AppVersion other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreRelease);

    public static bool operator ==(AppVersion? left, AppVersion? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(AppVersion? left, AppVersion? right) => !(left == right);

    public static bool operator <(AppVersion? left, AppVersion? right) => Compare(left, right) < 0;

    public static bool operator >(AppVersion? left, AppVersion? right) => Compare(left, right) > 0;

    public static bool operator <=(AppVersion? left, AppVersion? right) => Compare(left, right) <= 0;

    public static bool operator >=(AppVersion? left, AppVersion? right) => Compare(left, right) >= 0;

    private static int Compare(AppVersion? left, AppVersion? right) => left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    private static bool TryPart(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value <= MaxPart;

    /// <summary>SemVer 2.0 §11: a release outranks any pre-release; identifiers compare numerically or ordinally.</summary>
    private static int ComparePreRelease(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null ? (right is null ? 0 : 1) : -1;
        }

        var a = left.Split('.');
        var b = right.Split('.');
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            var aNumeric = long.TryParse(a[i], NumberStyles.None, CultureInfo.InvariantCulture, out var an);
            var bNumeric = long.TryParse(b[i], NumberStyles.None, CultureInfo.InvariantCulture, out var bn);
            var c = (aNumeric, bNumeric) switch
            {
                (true, true) => an.CompareTo(bn),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a[i], b[i]),
            };
            if (c != 0)
            {
                return Math.Sign(c);
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    [GeneratedRegex(@"^(?<major>0|[1-9]\d{0,4})\.(?<minor>0|[1-9]\d{0,4})\.(?<patch>0|[1-9]\d{0,4})(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+(?<build>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$",
        RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Pattern();
}
