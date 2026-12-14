namespace ArchiveX.Application.Settings;

/// <summary>
/// Phase 20 completion (ADR-169): a named arrangement of the main window — the page it opens on, the sections it hides from the
/// navigation pane and, optionally, the library layout. Stored in the settings file without a schema change (older files load with no
/// workspaces). A workspace only arranges the interface: it never hides data, changes a catalog or turns a feature on or off.
/// </summary>
public sealed record WorkspaceDefinition
{
    public const int MaxNameLength = 60;

    public Guid Id { get; init; }

    public string Name { get; init; } = string.Empty;

    /// <summary>A navigation key (see the Presentation layer's NavigationKeys). An unknown key falls back to the Dashboard when applied.</summary>
    public string StartPage { get; init; } = string.Empty;

    /// <summary>Navigation keys hidden from the pane. Unknown keys are ignored when applied; the Dashboard and Settings are never hidden.</summary>
    public IReadOnlyList<string> HiddenSections { get; init; } = [];

    /// <summary>The library layout the workspace switches to, or null to leave the current layout alone.</summary>
    public LibraryLayout? LibraryLayout { get; init; }

    /// <summary>Value equality including the hidden sections (a record compares the list by reference).</summary>
    public bool Equals(WorkspaceDefinition? other) =>
        other is not null
        && Id == other.Id
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && string.Equals(StartPage, other.StartPage, StringComparison.Ordinal)
        && LibraryLayout == other.LibraryLayout
        && (HiddenSections ?? []).SequenceEqual(other.HiddenSections ?? [], StringComparer.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(Id, StringComparer.Ordinal.GetHashCode(Name ?? string.Empty), StringComparer.Ordinal.GetHashCode(StartPage ?? string.Empty),
            LibraryLayout, (HiddenSections ?? []).Count);
}

/// <summary>Structural checks for workspaces read from a settings file that may have been edited by hand.</summary>
public static class WorkspaceRules
{
    public const int MaxWorkspaces = 10;
    public const int MaxHiddenSections = 32;
    public const int MaxKeyLength = 64;

    /// <summary>Whether <paramref name="name"/> can name a new workspace (not blank, not too long, not taken, case-insensitively).</summary>
    public static bool IsUsableName(string? name, IEnumerable<WorkspaceDefinition> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        var trimmed = name?.Trim();
        return !string.IsNullOrEmpty(trimmed)
            && trimmed.Length <= WorkspaceDefinition.MaxNameLength
            && !trimmed.Any(char.IsControl)
            && !existing.Any(w => string.Equals(w.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Keeps the well-formed workspaces in order: a non-empty id seen for the first time, a usable name, a start page that looks like a key,
    /// at most <see cref="MaxHiddenSections"/> distinct hidden keys and a defined layout. At most <see cref="MaxWorkspaces"/> are kept.
    /// The active workspace is cleared when it no longer exists.
    /// </summary>
    public static AppSettings Normalize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var kept = new List<WorkspaceDefinition>();
        foreach (var w in settings.Workspaces ?? [])
        {
            if (kept.Count >= MaxWorkspaces)
            {
                break;
            }

            if (w is null || w.Id == Guid.Empty || kept.Any(k => k.Id == w.Id) || !IsUsableName(w.Name, kept) || !IsKey(w.StartPage))
            {
                continue;
            }

            var hidden = (w.HiddenSections ?? []).Where(IsKey).Distinct(StringComparer.Ordinal).Take(MaxHiddenSections).ToArray();
            var layout = w.LibraryLayout is { } l && Enum.IsDefined(l) ? l : (LibraryLayout?)null;
            kept.Add(w with { Name = w.Name.Trim(), HiddenSections = hidden, LibraryLayout = layout });
        }

        var active = settings.ActiveWorkspaceId is { } id && kept.Any(k => k.Id == id) ? id : (Guid?)null;
        return settings with { Workspaces = kept, ActiveWorkspaceId = active };
    }

    public static WorkspaceDefinition? Active(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.ActiveWorkspaceId is { } id ? settings.Workspaces?.FirstOrDefault(w => w.Id == id) : null;
    }

    private static bool IsKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= MaxKeyLength && key.All(char.IsAsciiLetterOrDigit);
}
