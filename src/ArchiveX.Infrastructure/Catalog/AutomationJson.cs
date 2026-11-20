using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Automation;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Automation;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Persisted form of a rule definition (<c>AutomationRules.definition_json</c>) and of the rules frozen in a run
/// (<c>AutomationRuns.rules_json</c>). Version 1: <c>where</c> is a Phase 12 stored filter (the same format and validation as smart
/// collections, <see cref="SmartFilterJson"/>), <c>actions</c> are pinned numeric kinds with target ids. Anything unknown —
/// a newer version, an unknown action kind, an extra property, a malformed condition — makes the definition unreadable
/// (<see cref="FormatException"/>): such a rule is shown as invalid and never runs.
/// </summary>
internal static class AutomationJson
{
    public const int CurrentVersion = 1;
    public const int MaxLength = 65_536;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16,
    };

    public static string SerializeDefinition(AutomationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var json = JsonSerializer.Serialize(new Definition
        {
            Version = CurrentVersion,
            Where = SmartFilterJson.Serialize(new ItemQuery { Where = rule.Condition }),
            Actions = rule.Actions.Select(a => (ActionNode?)new ActionNode { Kind = (int)a.Kind, Target = a.TargetId, Name = a.TargetName }).ToList(),
        }, Options);
        if (json.Length > MaxLength)
        {
            throw new ArgumentException("The rule is too large to store.");
        }

        return json;
    }

    /// <summary>Reads a stored definition into a validated rule (with the row's own columns).</summary>
    /// <exception cref="FormatException">The definition is unreadable, from a newer version, or invalid.</exception>
    public static AutomationRule DeserializeRule(Guid id, string name, string? description, bool enabled, int order, int triggers, string json, int version,
        DateTimeOffset created, DateTimeOffset modified, DateTimeOffset? enabledUtc)
    {
        if (json is null || json.Length > MaxLength)
        {
            throw new FormatException("The rule definition is missing or too large.");
        }

        Definition? d;
        try
        {
            d = JsonSerializer.Deserialize<Definition>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The rule definition is malformed.", ex);
        }

        if (d is null || d.Version != CurrentVersion)
        {
            throw new FormatException("The rule definition has an unsupported version.");
        }

        if (d.Where is null || d.Actions is null)
        {
            throw new FormatException("The rule definition has no condition or no actions.");
        }

        var filter = SmartFilterJson.Deserialize(d.Where);
        if (filter.Where is null || filter with { Where = null, Sort = default } != new ItemQuery())
        {
            throw new FormatException("A rule condition is stored as compound conditions only.");
        }

        try
        {
            var rule = new AutomationRule
            {
                Id = id,
                Name = name,
                Description = description,
                IsEnabled = enabled,
                Order = order,
                Triggers = (AutomationTriggers)triggers,
                Condition = filter.Where,
                Actions = d.Actions.Select(a => a is null
                    ? throw new ArgumentException("Empty action.")
                    : new AutomationAction((AutomationActionKind)a.Kind, a.Target) { TargetName = a.Name }).ToList(),
                Version = version,
                CreatedUtc = created,
                ModifiedUtc = modified,
                EnabledUtc = enabledUtc,
            };
            rule.Validate();
            return rule;
        }
        catch (ArgumentException ex)
        {
            throw new FormatException("The rule definition is invalid: " + ex.Message, ex);
        }
    }

    /// <summary>The rules of a run, frozen with every field (so a resumed run and the history use exactly them).</summary>
    public static string SerializeRunRules(IReadOnlyList<AutomationRule> rules) =>
        JsonSerializer.Serialize(rules.Select(r => new FrozenRule
        {
            Id = r.Id,
            Name = r.Name,
            Order = r.Order,
            Triggers = (int)r.Triggers,
            Version = r.Version,
            Definition = SerializeDefinition(r),
        }).ToList(), Options);

    public static IReadOnlyList<AutomationRule> DeserializeRunRules(string json)
    {
        List<FrozenRule>? list;
        try
        {
            list = JsonSerializer.Deserialize<List<FrozenRule>>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The rules of the run cannot be read.", ex);
        }

        return (list ?? []).Select(f => DeserializeRule(f.Id, f.Name ?? "?", null, true, f.Order, f.Triggers, f.Definition ?? string.Empty, Math.Max(1, f.Version),
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null)).ToList();
    }

    public static IReadOnlyList<AutomationRuleRef> DeserializeRunRuleRefs(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<FrozenRule>>(json, Options) ?? []).Select(f => new AutomationRuleRef(f.Id, f.Name ?? "?", f.Version)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class Definition
    {
        public int Version { get; set; }

        public string? Where { get; set; }

        public List<ActionNode?>? Actions { get; set; }
    }

    private sealed class ActionNode
    {
        public int Kind { get; set; }

        public Guid? Target { get; set; }

        public string? Name { get; set; }
    }

    private sealed class FrozenRule
    {
        public Guid Id { get; set; }

        public string? Name { get; set; }

        public int Order { get; set; }

        public int Triggers { get; set; }

        public int Version { get; set; }

        public string? Definition { get; set; }
    }
}
