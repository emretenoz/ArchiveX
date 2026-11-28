using System.Globalization;
using System.Text;
using System.Text.Json;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Security;
using ArchiveX.Domain.FileOperations;

namespace ArchiveX.Application.Workflows;

// Phase 20 (ADR-153): reusable operation presets and their import/export format. A preset is data only: what kind of operation it
// prepares and the values of that operation's fields. Applying a preset fills the same dialog the user would fill by hand; it is then
// planned, previewed and approved like any operation. A preset never runs anything, and nothing in the format is interpreted as code.

/// <summary>What a preset prepares.</summary>
public enum PresetKind
{
    Rename = 1,
    Copy = 2,
    Move = 3,
}

/// <summary>A named, reusable set of values for one operation dialog.</summary>
public sealed record OperationPreset
{
    public const int MaxNameLength = 100;

    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required PresetKind Kind { get; init; }

    /// <summary>Rename presets: the naming rules.</summary>
    public RenameSpec? Rename { get; init; }

    /// <summary>Copy and move presets: a suggested destination folder (checked again by the planner every time it is used).</summary>
    public string? Destination { get; init; }

    public ConflictPolicy Policy { get; init; }

    /// <summary>Shipped with ArchiveX (read-only, not exported).</summary>
    public bool BuiltIn { get; init; }
}

/// <summary>A versioned set of presets: the import/export document and the stored file.</summary>
public sealed record WorkflowConfiguration(IReadOnlyList<OperationPreset> Presets)
{
    public const string Format = "archivex.workflows";
    public const int CurrentVersion = 1;
    public const int MaxBytes = 256 * 1024;
    public const int MaxPresets = 200;

    public static WorkflowConfiguration Empty { get; } = new([]);
}

/// <summary>Why a workflow configuration was refused. Each value has a localized text (Workflow_Problem_*).</summary>
public enum WorkflowProblem
{
    None = 0,
    TooLarge,
    NotJson,
    WrongFormat,
    UnsupportedVersion,
    UnknownProperty,
    MissingProperty,
    InvalidValue,
    TooManyPresets,
    DuplicateId,
    InvalidTemplate,
}

public sealed class WorkflowConfigurationException : Exception
{
    public WorkflowConfigurationException(WorkflowProblem problem, string message)
        : base(message) => Problem = problem;

    public WorkflowConfigurationException(WorkflowProblem problem, string message, Exception innerException)
        : base(message, innerException) => Problem = problem;

    public WorkflowConfigurationException()
    {
    }

    public WorkflowConfigurationException(string message)
        : base(message)
    {
    }

    public WorkflowConfigurationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public WorkflowProblem Problem { get; }
}

/// <summary>
/// Reads and writes <see cref="WorkflowConfiguration"/> documents. Reading is strict: the document must name the format and a version
/// this build knows, every object may contain only the properties of this schema (anything else — <c>$type</c>, <c>script</c>, a
/// command — is refused, not ignored), every value is checked (enumerations from closed lists, numbers in range, names without control
/// characters, templates by <see cref="RenameTemplate"/>, destinations by <see cref="PathPolicy"/>), and the file size and nesting are
/// bounded. A refused document changes nothing.
/// </summary>
public static class WorkflowConfigurationSerializer
{
    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow };

    private static readonly string[] RootProperties = ["format", "version", "presets"];
    private static readonly string[] PresetProperties = ["id", "name", "kind", "rename", "destination", "conflictPolicy"];
    private static readonly string[] RenameProperties =
        ["template", "find", "replace", "matchCase", "case", "extensionCase", "counterStart", "counterStep", "order", "keepRelatedTogether", "culture"];

    public static string Serialize(WorkflowConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", WorkflowConfiguration.Format);
            w.WriteNumber("version", WorkflowConfiguration.CurrentVersion);
            w.WriteStartArray("presets");
            foreach (var p in configuration.Presets.Where(p => !p.BuiltIn))
            {
                w.WriteStartObject();
                w.WriteString("id", p.Id.ToString("D"));
                w.WriteString("name", p.Name);
                w.WriteString("kind", Name(p.Kind));
                if (p.Rename is { } r)
                {
                    w.WriteStartObject("rename");
                    w.WriteString("template", r.Template);
                    if (!string.IsNullOrEmpty(r.Find))
                    {
                        w.WriteString("find", r.Find);
                        w.WriteString("replace", r.Replace);
                        w.WriteBoolean("matchCase", r.MatchCase);
                    }

                    w.WriteString("case", Name(r.Case));
                    w.WriteString("extensionCase", Name(r.ExtensionCase));
                    w.WriteNumber("counterStart", r.CounterStart);
                    w.WriteNumber("counterStep", r.CounterStep);
                    w.WriteString("order", Name(r.Order));
                    w.WriteBoolean("keepRelatedTogether", r.KeepRelatedTogether);
                    if (!string.IsNullOrEmpty(r.CultureName))
                    {
                        w.WriteString("culture", r.CultureName);
                    }

                    w.WriteEndObject();
                }

                if (p.Destination is { } d)
                {
                    w.WriteString("destination", d);
                }

                w.WriteString("conflictPolicy", p.Policy == ConflictPolicy.KeepBoth ? "keepBoth" : "skip");
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Parses and validates a document. Throws <see cref="WorkflowConfigurationException"/> naming the first problem.</summary>
    public static WorkflowConfiguration Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > WorkflowConfiguration.MaxBytes)
        {
            throw Fail(WorkflowProblem.TooLarge, $"The file is larger than {WorkflowConfiguration.MaxBytes / 1024} KB.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new WorkflowConfigurationException(WorkflowProblem.NotJson, "The file is not valid JSON: " + ex.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            RequireObject(root, "document");
            OnlyKnown(root, RootProperties, "document");
            if (String(root, "format", required: true) != WorkflowConfiguration.Format)
            {
                throw Fail(WorkflowProblem.WrongFormat, "This is not an ArchiveX workflow configuration.");
            }

            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v))
            {
                throw Fail(WorkflowProblem.MissingProperty, "The configuration has no version.");
            }

            if (v != WorkflowConfiguration.CurrentVersion)
            {
                // A newer (or older, unknown) version could mean fields this build does not understand: refuse rather than guess.
                throw Fail(WorkflowProblem.UnsupportedVersion,
                    string.Create(CultureInfo.InvariantCulture, $"Version {v} is not supported; this ArchiveX reads version {WorkflowConfiguration.CurrentVersion}."));
            }

            if (!root.TryGetProperty("presets", out var presets) || presets.ValueKind != JsonValueKind.Array)
            {
                throw Fail(WorkflowProblem.MissingProperty, "The configuration has no list of presets.");
            }

            if (presets.GetArrayLength() > WorkflowConfiguration.MaxPresets)
            {
                throw Fail(WorkflowProblem.TooManyPresets, $"At most {WorkflowConfiguration.MaxPresets} presets are allowed.");
            }

            var list = new List<OperationPreset>();
            var ids = new HashSet<Guid>();
            foreach (var element in presets.EnumerateArray())
            {
                var preset = ParsePreset(element);
                if (!ids.Add(preset.Id))
                {
                    throw Fail(WorkflowProblem.DuplicateId, "Two presets have the same id.");
                }

                list.Add(preset);
            }

            return new WorkflowConfiguration(list);
        }
    }

    /// <summary>Validates one preset as the parser would (used before storing a preset the user created).</summary>
    public static void Validate(OperationPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        _ = ParsePresetFromJson(Serialize(new WorkflowConfiguration([preset with { BuiltIn = false }])));
    }

    private static OperationPreset ParsePresetFromJson(string json) => Parse(json).Presets[0];

    private static OperationPreset ParsePreset(JsonElement e)
    {
        RequireObject(e, "preset");
        OnlyKnown(e, PresetProperties, "preset");
        if (!Guid.TryParseExact(String(e, "id", required: true), "D", out var id) || id == Guid.Empty)
        {
            throw Fail(WorkflowProblem.InvalidValue, "A preset id is not a valid identifier.");
        }

        var name = String(e, "name", required: true)!.Trim();
        if (name.Length is 0 or > OperationPreset.MaxNameLength || name.Any(char.IsControl))
        {
            throw Fail(WorkflowProblem.InvalidValue, $"A preset name must have 1 to {OperationPreset.MaxNameLength} characters and no control characters.");
        }

        var kind = String(e, "kind", required: true) switch
        {
            "rename" => PresetKind.Rename,
            "copy" => PresetKind.Copy,
            "move" => PresetKind.Move,
            var other => throw Fail(WorkflowProblem.InvalidValue, $"Unknown preset kind '{other}'."),
        };
        var policy = String(e, "conflictPolicy", required: false) switch
        {
            null or "skip" => ConflictPolicy.Skip,
            "keepBoth" => ConflictPolicy.KeepBoth,
            var other => throw Fail(WorkflowProblem.InvalidValue, $"Unknown conflict policy '{other}' (only skip and keepBoth; nothing is ever replaced)."),
        };

        RenameSpec? rename = null;
        if (e.TryGetProperty("rename", out var r))
        {
            if (kind != PresetKind.Rename)
            {
                throw Fail(WorkflowProblem.UnknownProperty, "Only rename presets have naming rules.");
            }

            rename = ParseRename(r);
        }
        else if (kind == PresetKind.Rename)
        {
            throw Fail(WorkflowProblem.MissingProperty, "A rename preset needs naming rules.");
        }

        var destination = String(e, "destination", required: false);
        if (destination is not null)
        {
            if (kind == PresetKind.Rename)
            {
                throw Fail(WorkflowProblem.UnknownProperty, "A rename preset has no destination.");
            }

            if (!PathPolicy.Check(destination).IsValid)
            {
                throw Fail(WorkflowProblem.InvalidValue, "The destination folder of a preset is not a valid absolute folder path.");
            }
        }

        return new OperationPreset { Id = id, Name = name, Kind = kind, Rename = rename, Destination = destination, Policy = policy };
    }

    private static RenameSpec ParseRename(JsonElement r)
    {
        RequireObject(r, "naming rules");
        OnlyKnown(r, RenameProperties, "naming rules");
        var spec = new RenameSpec
        {
            Template = String(r, "template", required: true)!,
            Find = String(r, "find", required: false),
            Replace = String(r, "replace", required: false) ?? string.Empty,
            MatchCase = Bool(r, "matchCase") ?? false,
            Case = Enum<NameCase>(r, "case") ?? NameCase.Keep,
            ExtensionCase = Enum<ExtensionCase>(r, "extensionCase") ?? ExtensionCase.Keep,
            CounterStart = Int(r, "counterStart") ?? 1,
            CounterStep = Int(r, "counterStep") ?? 1,
            Order = Enum<RenameOrder>(r, "order") ?? RenameOrder.Name,
            KeepRelatedTogether = Bool(r, "keepRelatedTogether") ?? true,
            CultureName = String(r, "culture", required: false),
        };
        try
        {
            RenameTemplate.ValidateSpec(spec);
        }
        catch (RenameTemplateException ex)
        {
            throw new WorkflowConfigurationException(WorkflowProblem.InvalidTemplate, ex.Message, ex);
        }

        return spec;
    }

    private static string Name<T>(T value) where T : struct, Enum
    {
        var text = value.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

    private static T? Enum<T>(JsonElement e, string property) where T : struct, Enum
    {
        var text = String(e, property, required: false);
        if (text is null)
        {
            return null;
        }

        foreach (var value in System.Enum.GetValues<T>())
        {
            if (string.Equals(Name(value), text, StringComparison.Ordinal))
            {
                return value;
            }
        }

        throw Fail(WorkflowProblem.InvalidValue, $"'{text}' is not an allowed value of {property}.");
    }

    private static string? String(JsonElement e, string property, bool required)
    {
        if (!e.TryGetProperty(property, out var value))
        {
            return required ? throw Fail(WorkflowProblem.MissingProperty, $"The property {property} is missing.") : null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw Fail(WorkflowProblem.InvalidValue, $"The property {property} must be text.");
        }

        var text = value.GetString()!;
        if (text.Length > 1024 || text.Any(c => c < 0x20))
        {
            throw Fail(WorkflowProblem.InvalidValue, $"The property {property} is too long or contains control characters.");
        }

        return text;
    }

    private static bool? Bool(JsonElement e, string property) =>
        !e.TryGetProperty(property, out var value) ? null
        : value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Fail(WorkflowProblem.InvalidValue, $"The property {property} must be true or false."),
        };

    private static int? Int(JsonElement e, string property) =>
        !e.TryGetProperty(property, out var value) ? null
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n
        : throw Fail(WorkflowProblem.InvalidValue, $"The property {property} must be a whole number.");

    private static void RequireObject(JsonElement e, string what)
    {
        if (e.ValueKind != JsonValueKind.Object)
        {
            throw Fail(WorkflowProblem.InvalidValue, $"The {what} must be a JSON object.");
        }
    }

    private static void OnlyKnown(JsonElement e, string[] allowed, string what)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in e.EnumerateObject())
        {
            if (!allowed.Contains(p.Name, StringComparer.Ordinal))
            {
                throw Fail(WorkflowProblem.UnknownProperty, $"The {what} contains '{p.Name}', which is not part of the format. Nothing was imported.");
            }

            if (!seen.Add(p.Name))
            {
                throw Fail(WorkflowProblem.InvalidValue, $"The {what} contains '{p.Name}' twice.");
            }
        }
    }

    private static WorkflowConfigurationException Fail(WorkflowProblem problem, string message) => new(problem, message);
}

/// <summary>Presets that ship with ArchiveX: starting points the user can apply or copy, never changed or exported.</summary>
public static class WorkflowTemplates
{
    public static IReadOnlyList<OperationPreset> BuiltIn { get; } =
    [
        new OperationPreset
        {
            Id = Guid.Parse("6a2f1c00-0000-4000-8000-000000000001"), Name = "Date taken + number", Kind = PresetKind.Rename, BuiltIn = true,
            Rename = new RenameSpec { Template = "{taken:yyyy-MM-dd} {n:3}", Order = RenameOrder.Taken },
        },
        new OperationPreset
        {
            Id = Guid.Parse("6a2f1c00-0000-4000-8000-000000000002"), Name = "Folder name + number", Kind = PresetKind.Rename, BuiltIn = true,
            Rename = new RenameSpec { Template = "{folder} {n:3}" },
        },
        new OperationPreset
        {
            Id = Guid.Parse("6a2f1c00-0000-4000-8000-000000000003"), Name = "Lower-case names", Kind = PresetKind.Rename, BuiltIn = true,
            Rename = new RenameSpec { Template = "{name}", Case = NameCase.Lower, ExtensionCase = ExtensionCase.Lower },
        },
    ];
}

/// <summary>Stored presets (a JSON file next to the settings; atomic writes; a corrupt file is set aside, never overwritten).</summary>
public interface IWorkflowPresetStore
{
    Task<WorkflowConfiguration> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(WorkflowConfiguration configuration, CancellationToken cancellationToken = default);
}

/// <summary>Presets for the UI: the built-in templates and the user's own, add, delete, import and export.</summary>
public sealed class WorkflowPresetService : IDisposable
{
    private readonly IWorkflowPresetStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkflowPresetService(IWorkflowPresetStore store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Built-in templates first, then the user's presets in the order they were added.</summary>
    public async Task<IReadOnlyList<OperationPreset>> ListAsync(CancellationToken cancellationToken = default) =>
        [.. WorkflowTemplates.BuiltIn, .. (await _store.LoadAsync(cancellationToken).ConfigureAwait(false)).Presets];

    public Task<OperationPreset> AddAsync(string name, PresetKind kind, RenameSpec? rename, string? destination, ConflictPolicy policy, CancellationToken cancellationToken = default)
    {
        var preset = new OperationPreset { Id = Guid.NewGuid(), Name = name.Trim(), Kind = kind, Rename = rename, Destination = destination, Policy = policy };
        WorkflowConfigurationSerializer.Validate(preset);
        return UpdateAsync(c => c.Presets.Count >= WorkflowConfiguration.MaxPresets
            ? throw new WorkflowConfigurationException(WorkflowProblem.TooManyPresets, $"At most {WorkflowConfiguration.MaxPresets} presets are allowed.")
            : new WorkflowConfiguration([.. c.Presets, preset]), preset, cancellationToken);
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var removed = false;
        await UpdateAsync(c =>
        {
            removed = c.Presets.Any(p => p.Id == id);
            return new WorkflowConfiguration([.. c.Presets.Where(p => p.Id != id)]);
        }, 0, cancellationToken).ConfigureAwait(false);
        return removed;
    }

    /// <summary>The user's presets as a document (built-in templates are not exported).</summary>
    public async Task<string> ExportAsync(CancellationToken cancellationToken = default) =>
        WorkflowConfigurationSerializer.Serialize(await _store.LoadAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Validates the whole document first; only a valid one changes anything. Imported presets get new ids (they never replace an
    /// existing preset). Returns how many were added. Throws <see cref="WorkflowConfigurationException"/> for an invalid document.
    /// </summary>
    public async Task<int> ImportAsync(string json, CancellationToken cancellationToken = default)
    {
        var imported = WorkflowConfigurationSerializer.Parse(json);
        await UpdateAsync(c =>
        {
            if (c.Presets.Count + imported.Presets.Count > WorkflowConfiguration.MaxPresets)
            {
                throw new WorkflowConfigurationException(WorkflowProblem.TooManyPresets, $"At most {WorkflowConfiguration.MaxPresets} presets are allowed.");
            }

            return new WorkflowConfiguration([.. c.Presets, .. imported.Presets.Select(p => p with { Id = Guid.NewGuid() })]);
        }, 0, cancellationToken).ConfigureAwait(false);
        return imported.Presets.Count;
    }

    public void Dispose() => _gate.Dispose();

    private async Task<T> UpdateAsync<T>(Func<WorkflowConfiguration, WorkflowConfiguration> change, T result, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var next = change(await _store.LoadAsync(cancellationToken).ConfigureAwait(false));
            await _store.SaveAsync(next, cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }
}
