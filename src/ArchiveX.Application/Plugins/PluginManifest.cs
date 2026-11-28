using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchiveX.Domain.Search;
using ArchiveX.Plugin;

namespace ArchiveX.Application.Plugins;

/// <summary>A plugin version: <c>MAJOR.MINOR.PATCH</c> with an optional pre-release label (SemVer 2 ordering, no build metadata).</summary>
public sealed partial record PluginVersion(int Major, int Minor, int Patch, string? PreRelease) : IComparable<PluginVersion>
{
    [GeneratedRegex(@"^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})(?:-([0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*))?$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex Pattern();

    public static PluginVersion? TryParse(string? text)
    {
        if (text is null || text.Length > 48)
        {
            return null;
        }

        var m = Pattern().Match(text);
        return m.Success
            ? new PluginVersion(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), m.Groups[4].Success ? m.Groups[4].Value : null)
            : null;
    }

    public int CompareTo(PluginVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var c = Major.CompareTo(other.Major);
        c = c != 0 ? c : Minor.CompareTo(other.Minor);
        c = c != 0 ? c : Patch.CompareTo(other.Patch);
        if (c != 0)
        {
            return c;
        }

        // A version without a pre-release label is newer than the same version with one.
        return (PreRelease, other.PreRelease) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => ComparePreRelease(PreRelease, other.PreRelease),
        };
    }

    private static int ComparePreRelease(string a, string b)
    {
        var x = a.Split('.');
        var y = b.Split('.');
        for (var i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            var xn = long.TryParse(x[i], NumberStyles.None, CultureInfo.InvariantCulture, out var xv);
            var yn = long.TryParse(y[i], NumberStyles.None, CultureInfo.InvariantCulture, out var yv);
            var c = (xn, yn) switch
            {
                (true, true) => xv.CompareTo(yv),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(x[i], y[i]),
            };
            if (c != 0)
            {
                return c;
            }
        }

        return x.Length.CompareTo(y.Length);
    }

    public static bool operator <(PluginVersion? left, PluginVersion? right) => Compare(left, right) < 0;

    public static bool operator <=(PluginVersion? left, PluginVersion? right) => Compare(left, right) <= 0;

    public static bool operator >(PluginVersion? left, PluginVersion? right) => Compare(left, right) > 0;

    public static bool operator >=(PluginVersion? left, PluginVersion? right) => Compare(left, right) >= 0;

    private static int Compare(PluginVersion? left, PluginVersion? right) => left is null ? (right is null ? 0 : -1) : left.CompareTo(right);

    public override string ToString() => PreRelease is null ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";
}

/// <summary>The contract a plugin was built for: major must match the host, minor must not be newer than the host's.</summary>
public sealed record ContractRequirement(int Major, int Minor)
{
    public override string ToString() => $"{Major}.{Minor}";
}

/// <summary>One declared extension. <see cref="FileExtension"/>/<see cref="FormatName"/> only for exporters.</summary>
public sealed record PluginExtension(string Type, string? FileExtension, string? FormatName);

/// <summary>A validated manifest (manifest version 1). Text values are the plugin's own claims (shown as such).</summary>
public sealed record PluginManifest(
    string Id,
    string Name,
    string Description,
    PluginVersion Version,
    string Publisher,
    ContractRequirement Contract,
    string EntryAssembly,
    string EntryType,
    IReadOnlyList<PluginExtension> Extensions,
    IReadOnlyList<string> RequiredPermissions,
    IReadOnlyList<string> OptionalPermissions)
{
    public IEnumerable<string> DeclaredPermissions => RequiredPermissions.Concat(OptionalPermissions);

    public bool Declares(string permission) => RequiredPermissions.Contains(permission) || OptionalPermissions.Contains(permission);

    public bool Implements(string extensionType) => Extensions.Any(e => e.Type == extensionType);

    public PluginExtension? Exporter => Extensions.FirstOrDefault(e => e.Type == PluginExtensionTypes.MetadataExporter);
}

/// <summary>Why a manifest was refused (UI text: <c>Plugins_Manifest_{Code}</c>).</summary>
public enum ManifestError
{
    TooLarge,
    NotJson,
    TooDeep,
    NotAnObject,
    DuplicateField,
    UnknownField,
    MissingField,
    WrongType,
    UnsupportedManifestVersion,
    InvalidId,
    ReservedId,
    InvalidText,
    InvalidVersion,
    InvalidContract,
    InvalidEntryPoint,
    InvalidExtension,
    DuplicateExtension,
    UnknownPermission,
    DuplicatePermission,
    MissingRequiredPermission,
}

public sealed record ManifestProblem(ManifestError Error, string Field);

public sealed record ManifestParseResult(PluginManifest? Manifest, IReadOnlyList<ManifestProblem> Problems)
{
    public bool IsValid => Manifest is not null && Problems.Count == 0;
}

/// <summary>
/// Strict, bounded manifest reader (docs/PLUGIN_SDK.md §5, ADR-129). JSON only (no comments, no trailing commas), at most 64 KiB and
/// depth 8, every field typed and known, duplicate fields refused. Nothing in a manifest names a CLR type to instantiate here; the
/// entry type is a string the restricted host resolves inside the plugin's own folder. All problems are reported, not only the first.
/// </summary>
public static partial class PluginManifestParser
{
    public const string FileName = "archivex-plugin.json";
    public const int MaxBytes = 64 * 1024;
    public const int MaxDepth = 8;
    public const int CurrentManifestVersion = 1;

    private static readonly string[] TopLevel = ["manifestVersion", "id", "name", "description", "version", "publisher", "contract", "entryPoint", "extensions", "permissions"];

    public static readonly IReadOnlyList<string> KnownPermissions =
        [PluginPermissions.ReadItems, PluginPermissions.ReadTags, PluginPermissions.WriteLabels, PluginPermissions.WriteExport];

    [GeneratedRegex(@"^[a-z0-9]+(?:[.-][a-z0-9]+)*$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex TypePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,122}\.dll$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex AssemblyPattern();

    [GeneratedRegex(@"^[a-z0-9]{1,8}$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex FileExtensionPattern();

    [GeneratedRegex(@"^([1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})$", RegexOptions.CultureInvariant, 100)]
    private static partial Regex ContractPattern();

    /// <summary>
    /// Check #2 (CHECK2-002): the only file types an exporter may produce. Inert data and text formats that Windows opens in a viewer or
    /// editor, never in a script host or installer; a manifest naming anything else is invalid, and the export service refuses any other
    /// destination extension. HTML and SVG are left out because they can carry script.
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedExportExtensions =
        new HashSet<string>(["csv", "tsv", "txt", "json", "jsonl", "ndjson", "xml", "md", "yaml", "yml"], StringComparer.Ordinal);

    public static bool IsAllowedExportExtension(string extension) =>
        AllowedExportExtensions.Contains(extension.TrimStart('.').ToLowerInvariant());

    /// <summary>Which permissions each extension type cannot work without (they must be in <c>required</c>).</summary>
    public static IReadOnlyList<string> PermissionsNeededBy(string extensionType) => extensionType switch
    {
        PluginExtensionTypes.MetadataClassifier => [PluginPermissions.ReadItems, PluginPermissions.WriteLabels],
        PluginExtensionTypes.MetadataExporter => [PluginPermissions.ReadItems, PluginPermissions.WriteExport],
        _ => [],
    };

    public static ManifestParseResult Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > MaxBytes)
        {
            return Fail(ManifestError.TooLarge, "$");
        }

        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = MaxDepth, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
        }
        catch (JsonException ex) when (ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ManifestError.TooDeep, "$");
        }
        catch (JsonException)
        {
            return Fail(ManifestError.NotJson, "$");
        }
        catch (ArgumentException)
        {
            return Fail(ManifestError.NotJson, "$");
        }

        using (document)
        {
            var problems = new List<ManifestProblem>();
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail(ManifestError.NotAnObject, "$");
            }

            var fields = Fields(root, "$", TopLevel, problems);
            if (!fields.TryGetValue("manifestVersion", out var mv) || mv.ValueKind != JsonValueKind.Number || !mv.TryGetInt32(out var manifestVersion))
            {
                problems.Add(new(fields.ContainsKey("manifestVersion") ? ManifestError.WrongType : ManifestError.MissingField, "manifestVersion"));
                return new ManifestParseResult(null, problems);
            }

            if (manifestVersion != CurrentManifestVersion)
            {
                // A newer manifest format is not read further: its other fields may mean something this version does not know.
                return Fail(ManifestError.UnsupportedManifestVersion, "manifestVersion");
            }

            var id = Text(fields, "id", 3, 64, problems);
            if (id is not null)
            {
                if (!IdPattern().IsMatch(id) || Security.PathPolicy.IsReservedName(id))
                {
                    // Check #2 (CHECK2-028): the id names the plugin's folders, so "nul", "con.x", "com1.tools"… are refused like a bad
                    // pattern (Windows maps such names to devices).
                    problems.Add(new(ManifestError.InvalidId, "id"));
                }
                else if (id.StartsWith("archivex", StringComparison.Ordinal))
                {
                    // No first-party plugins exist; an id that looks like one would only help impersonation (docs/PLUGIN_SECURITY.md §3).
                    problems.Add(new(ManifestError.ReservedId, "id"));
                }
            }

            var name = Text(fields, "name", 1, 80, problems);
            var description = OptionalText(fields, "description", 500, problems) ?? string.Empty;
            var publisher = Text(fields, "publisher", 1, 80, problems);
            var versionText = Text(fields, "version", 5, 48, problems);
            var version = versionText is null ? null : PluginVersion.TryParse(versionText);
            if (versionText is not null && version is null)
            {
                problems.Add(new(ManifestError.InvalidVersion, "version"));
            }

            var contractText = Text(fields, "contract", 3, 9, problems);
            ContractRequirement? contract = null;
            if (contractText is not null)
            {
                var m = ContractPattern().Match(contractText);
                if (m.Success)
                {
                    contract = new ContractRequirement(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                }
                else
                {
                    problems.Add(new(ManifestError.InvalidContract, "contract"));
                }
            }

            string? entryAssembly = null, entryType = null;
            if (Object(fields, "entryPoint", problems) is { } entry)
            {
                var ef = Fields(entry, "entryPoint", ["assembly", "type"], problems);
                entryAssembly = Text(ef, "assembly", 5, 128, problems, "entryPoint.");
                entryType = Text(ef, "type", 1, 256, problems, "entryPoint.");
                if (entryAssembly is not null && !AssemblyPattern().IsMatch(entryAssembly))
                {
                    problems.Add(new(ManifestError.InvalidEntryPoint, "entryPoint.assembly"));
                    entryAssembly = null;
                }

                if (entryType is not null && !TypePattern().IsMatch(entryType))
                {
                    problems.Add(new(ManifestError.InvalidEntryPoint, "entryPoint.type"));
                    entryType = null;
                }
            }

            var extensions = ReadExtensions(fields, problems);
            var (required, optional) = ReadPermissions(fields, problems);
            foreach (var extension in extensions)
            {
                foreach (var needed in PermissionsNeededBy(extension.Type))
                {
                    if (!required.Contains(needed))
                    {
                        problems.Add(new(ManifestError.MissingRequiredPermission, "permissions.required"));
                    }
                }
            }

            if (problems.Count > 0 || id is null || name is null || publisher is null || version is null || contract is null || entryAssembly is null || entryType is null)
            {
                return new ManifestParseResult(null, problems.Distinct().ToArray());
            }

            return new ManifestParseResult(new PluginManifest(id, name, description, version, publisher, contract, entryAssembly, entryType, extensions, required, optional), []);
        }
    }

    public static ManifestParseResult Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    private static ManifestParseResult Fail(ManifestError error, string field) => new(null, [new ManifestProblem(error, field)]);

    private static Dictionary<string, JsonElement> Fields(JsonElement obj, string path, string[] allowed, List<ManifestProblem> problems)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                problems.Add(new(ManifestError.UnknownField, path + "." + Shorten(property.Name)));
            }
            else if (!fields.TryAdd(property.Name, property.Value))
            {
                problems.Add(new(ManifestError.DuplicateField, path + "." + property.Name));
            }
        }

        return fields;
    }

    private static string Shorten(string name) => UntrustedText.ForDisplay(name, 40);

    private static JsonElement? Object(Dictionary<string, JsonElement> fields, string name, List<ManifestProblem> problems)
    {
        if (!fields.TryGetValue(name, out var value))
        {
            problems.Add(new(ManifestError.MissingField, name));
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new(ManifestError.WrongType, name));
            return null;
        }

        return value;
    }

    private static string? Text(Dictionary<string, JsonElement> fields, string name, int min, int max, List<ManifestProblem> problems, string prefix = "")
    {
        if (!fields.TryGetValue(name, out var value))
        {
            problems.Add(new(ManifestError.MissingField, prefix + name));
            return null;
        }

        return CheckText(value, prefix + name, min, max, problems);
    }

    private static string? OptionalText(Dictionary<string, JsonElement> fields, string name, int max, List<ManifestProblem> problems) =>
        fields.TryGetValue(name, out var value) ? CheckText(value, name, 0, max, problems) : null;

    private static string? CheckText(JsonElement value, string field, int min, int max, List<ManifestProblem> problems)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            problems.Add(new(ManifestError.WrongType, field));
            return null;
        }

        var text = value.GetString()!;
        if (text.Length < min || text.Length > max || text.Trim().Length != text.Length || UntrustedText.HasUnsafeCharacters(text))
        {
            problems.Add(new(ManifestError.InvalidText, field));
            return null;
        }

        return text;
    }

    private static List<PluginExtension> ReadExtensions(Dictionary<string, JsonElement> fields, List<ManifestProblem> problems)
    {
        var result = new List<PluginExtension>();
        if (!fields.TryGetValue("extensions", out var value))
        {
            problems.Add(new(ManifestError.MissingField, "extensions"));
            return result;
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 4)
        {
            problems.Add(new(value.ValueKind == JsonValueKind.Array ? ManifestError.InvalidExtension : ManifestError.WrongType, "extensions"));
            return result;
        }

        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                problems.Add(new(ManifestError.WrongType, "extensions[]"));
                continue;
            }

            var ef = Fields(element, "extensions[]", ["type", "fileExtension", "formatName"], problems);
            var type = Text(ef, "type", 1, 64, problems, "extensions[].");
            if (type is null)
            {
                continue;
            }

            if (type is not (PluginExtensionTypes.MetadataClassifier or PluginExtensionTypes.MetadataExporter))
            {
                problems.Add(new(ManifestError.InvalidExtension, "extensions[].type"));
                continue;
            }

            string? fileExtension = null, formatName = null;
            if (type == PluginExtensionTypes.MetadataExporter)
            {
                fileExtension = Text(ef, "fileExtension", 1, 8, problems, "extensions[].");
                formatName = Text(ef, "formatName", 1, 40, problems, "extensions[].");
                if (fileExtension is not null && (!FileExtensionPattern().IsMatch(fileExtension) || !IsAllowedExportExtension(fileExtension)))
                {
                    problems.Add(new(ManifestError.InvalidExtension, "extensions[].fileExtension"));
                }
            }
            else if (ef.ContainsKey("fileExtension") || ef.ContainsKey("formatName"))
            {
                problems.Add(new(ManifestError.UnknownField, "extensions[]"));
            }

            if (result.Any(e => e.Type == type))
            {
                problems.Add(new(ManifestError.DuplicateExtension, "extensions"));
                continue;
            }

            result.Add(new PluginExtension(type, fileExtension, formatName));
        }

        return result;
    }

    private static (List<string> Required, List<string> Optional) ReadPermissions(Dictionary<string, JsonElement> fields, List<ManifestProblem> problems)
    {
        List<string> required = [], optional = [];
        if (Object(fields, "permissions", problems) is not { } obj)
        {
            return (required, optional);
        }

        var pf = Fields(obj, "permissions", ["required", "optional"], problems);
        if (!pf.ContainsKey("required"))
        {
            problems.Add(new(ManifestError.MissingField, "permissions.required"));
        }

        foreach (var (name, list) in new[] { ("required", required), ("optional", optional) })
        {
            if (!pf.TryGetValue(name, out var array))
            {
                continue;
            }

            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > KnownPermissions.Count)
            {
                problems.Add(new(ManifestError.WrongType, "permissions." + name));
                continue;
            }

            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    problems.Add(new(ManifestError.WrongType, "permissions." + name));
                    continue;
                }

                var permission = element.GetString()!;
                if (!KnownPermissions.Contains(permission, StringComparer.Ordinal))
                {
                    // Unknown permissions are refused whether required or optional: contract 1.0 defines the complete list, and a
                    // permission from a newer contract minor is already refused by the compatibility check.
                    problems.Add(new(ManifestError.UnknownPermission, "permissions." + name));
                }
                else if (required.Contains(permission) || optional.Contains(permission))
                {
                    problems.Add(new(ManifestError.DuplicatePermission, "permissions." + name));
                }
                else
                {
                    list.Add(permission);
                }
            }
        }

        return (required, optional);
    }
}

/// <summary>Whether this ArchiveX can run a plugin built for a contract version (ADR-128).</summary>
public enum CompatibilityState
{
    Compatible,

    /// <summary>Built for another contract major (older or newer): the contract changed incompatibly in between.</summary>
    WrongMajor,

    /// <summary>Needs a newer contract minor than this ArchiveX has: update ArchiveX.</summary>
    NeedsNewerArchiveX,
}

public sealed record CompatibilityResult(CompatibilityState State, ContractRequirement Required, string HostContract)
{
    public bool IsCompatible => State == CompatibilityState.Compatible;
}

public static class PluginCompatibility
{
    /// <summary>Contract majors this ArchiveX can host. Only 1 exists; a future major lists the ones it still supports (deprecation).</summary>
    public static IReadOnlyList<int> SupportedMajors { get; } = [PluginContract.Major];

    public static CompatibilityResult Check(ContractRequirement required) => Check(required, PluginContract.Major, PluginContract.Minor);

    /// <summary>Testable form: the host's own contract version is a parameter.</summary>
    public static CompatibilityResult Check(ContractRequirement required, int hostMajor, int hostMinor)
    {
        ArgumentNullException.ThrowIfNull(required);
        var host = $"{hostMajor}.{hostMinor}";
        if (required.Major != hostMajor)
        {
            return new CompatibilityResult(CompatibilityState.WrongMajor, required, host);
        }

        return required.Minor > hostMinor
            ? new CompatibilityResult(CompatibilityState.NeedsNewerArchiveX, required, host)
            : new CompatibilityResult(CompatibilityState.Compatible, required, host);
    }
}
