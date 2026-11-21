using ArchiveX.Domain.Search;
using ArchiveX.Plugin;

namespace ArchiveX.Application.Plugins;

/// <summary>
/// The permission decision for one plugin call, made in the ArchiveX process (application-level authorization, docs/PLUGIN_SECURITY.md
/// §4). A call is allowed only when the plugin is installed, enabled, compatible, not quarantined or waiting for approval, implements the
/// extension, and every permission the call needs is both declared in the installed manifest and granted by the user. Pure function:
/// the tests call it directly and through every entry point that uses it.
/// </summary>
public static class PluginGate
{
    public static PluginRefusal? Check(PluginRecord? record, PluginManifest? manifest, string extensionType, IReadOnlyCollection<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        if (record is null || record.State != PluginInstallState.Installed || manifest is null)
        {
            return PluginRefusal.NotInstalled;
        }

        if (record.Quarantined)
        {
            return PluginRefusal.Quarantined;
        }

        if (record.NeedsApproval)
        {
            return PluginRefusal.NeedsApproval;
        }

        if (!record.Enabled)
        {
            return PluginRefusal.NotEnabled;
        }

        if (!PluginCompatibility.Check(manifest.Contract).IsCompatible)
        {
            return PluginRefusal.NotCompatible;
        }

        if (!manifest.Implements(extensionType))
        {
            return PluginRefusal.ExtensionNotDeclared;
        }

        foreach (var permission in permissions)
        {
            if (!manifest.Declares(permission))
            {
                return PluginRefusal.PermissionNotDeclared;
            }

            if (!record.Granted.Contains(permission, StringComparer.Ordinal))
            {
                return PluginRefusal.PermissionNotGranted;
            }
        }

        return null;
    }

    /// <summary>Permissions a grant set must contain (required) and may contain (declared); null when the set is acceptable.</summary>
    public static string? ValidateGrants(PluginManifest manifest, IReadOnlyCollection<string> grants)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(grants);
        foreach (var grant in grants)
        {
            if (!manifest.Declares(grant))
            {
                return "not-declared:" + grant;
            }
        }

        return manifest.RequiredPermissions.FirstOrDefault(r => !grants.Contains(r)) is { } missing ? "required:" + missing : null;
    }

    /// <summary>What a plugin may see of an item: tags only with the tag permission (ArchiveX never sends paths, content or GPS).</summary>
    public static IReadOnlyList<CatalogItem> Restrict(IReadOnlyList<CatalogItem> items, IReadOnlyCollection<string> granted)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(granted);
        return granted.Contains(PluginPermissions.ReadTags) ? items : [.. items.Select(i => i with { Tags = null })];
    }
}

/// <summary>Validation of plugin answers before anything is stored or written (contract-level validation).</summary>
public static class PluginOutputValidator
{
    /// <summary>
    /// Checks a classifier answer against the request: known ids only, each at most once, label count and length, no control or
    /// direction characters. Labels are trimmed and de-duplicated (case-insensitive, first spelling kept). Any violation rejects the
    /// whole answer (nothing of it is stored).
    /// </summary>
    public static IReadOnlyList<ItemLabels> Labels(IReadOnlyList<ItemLabels>? answer, IReadOnlyList<CatalogItem> request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (answer is null)
        {
            throw Invalid("null-answer");
        }

        if (answer.Count > request.Count)
        {
            throw Invalid("too-many-results");
        }

        var ids = new HashSet<Guid>(request.Select(i => i.Id));
        var answered = new HashSet<Guid>();
        var result = new List<ItemLabels>(answer.Count);
        foreach (var entry in answer)
        {
            if (entry is null || !ids.Contains(entry.ItemId))
            {
                throw Invalid("unknown-item");
            }

            if (!answered.Add(entry.ItemId))
            {
                throw Invalid("duplicate-item");
            }

            if (entry.Labels is null || entry.Labels.Count > ClassifierLimits.MaxLabelsPerItem)
            {
                throw Invalid("label-count");
            }

            var labels = new List<string>(entry.Labels.Count);
            foreach (var raw in entry.Labels)
            {
                var label = raw?.Trim();
                if (string.IsNullOrEmpty(label) || label.Length > ClassifierLimits.MaxLabelLength || UntrustedText.HasUnsafeCharacters(label) || HasControl(label))
                {
                    throw Invalid("label-text");
                }

                if (!labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                {
                    labels.Add(label);
                }
            }

            result.Add(new ItemLabels(entry.ItemId, labels));
        }

        return result;
    }

    /// <summary>Checks one piece of export text (size, no NUL, well-formed UTF-16) and the running total.</summary>
    public static string ExportText(string? text, ref long total)
    {
        if (text is null)
        {
            throw Invalid("null-text");
        }

        if (text.Length > ExportLimits.MaxChunkChars)
        {
            throw Invalid("chunk-too-large");
        }

        total += text.Length;
        if (total > ExportLimits.MaxTotalChars)
        {
            throw Invalid("export-too-large");
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0')
            {
                throw Invalid("nul-character");
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    throw Invalid("broken-surrogate");
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw Invalid("broken-surrogate");
            }
        }

        return text;
    }

    private static bool HasControl(string text)
    {
        foreach (var c in text)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static PluginHostException Invalid(string detail) => new(PluginFailureKind.InvalidOutput, detail);
}
