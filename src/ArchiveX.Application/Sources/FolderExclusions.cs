using ArchiveX.Application.Security;

namespace ArchiveX.Application.Sources;

/// <summary>The exclusions every newly added folder starts with; each can be switched off (the files stay protected).</summary>
[Flags]
public enum SystemExclusions
{
    None = 0,
    Windows = 1,
    ProgramFiles = 2,
    ProgramData = 4,
    AppData = 8,
    All = Windows | ProgramFiles | ProgramData | AppData,
}

/// <summary>A folder the user leaves out, relative to the registered folder. <paramref name="FileId"/> is filled in when it is saved.</summary>
public sealed record ExcludedFolder(string RelativePath, string? FileId = null)
{
    public Guid Id { get; init; }
}

public sealed record ExclusionSettings(SystemExclusions Defaults, IReadOnlyList<ExcludedFolder> Folders)
{
    public static ExclusionSettings None { get; } = new(SystemExclusions.None, []);
}

public enum ExclusionVerdict
{
    None = 0,
    Excluded = 1,

    /// <summary>
    /// Another folder now has the path of an excluded one. It is not treated as that exclusion (nothing goes to Trash) and, so that
    /// nothing private is indexed by accident, it is not scanned until the user saves the exclusions again.
    /// </summary>
    Unverified = 2,
}

/// <summary>Why a folder is left out; <paramref name="Key"/> is what the catalog records on the locations.</summary>
public readonly record struct ExclusionMatch(ExclusionVerdict Verdict, string? Key = null);

/// <summary>What one scan of one registered folder leaves out (ADR-171).</summary>
public sealed class ExclusionPlan
{
    private readonly string _root;
    private readonly string[] _owned;
    private readonly HashSet<string> _ownedIds;
    private readonly (SystemExclusions Bit, string Folder)[] _systemTargets;
    private readonly (uint, string)? _rootIdentity;
    private readonly SystemExclusions _defaults;
    private readonly SystemFolders _system;
    private readonly IReadOnlyList<ExcludedFolder> _folders;
    private readonly Dictionary<string, ExcludedFolder> _byPath;
    private readonly Dictionary<string, ExcludedFolder> _byId;

    private ExclusionPlan(string root, IEnumerable<string> ownedRoots, ExclusionSettings settings, SystemFolders system)
    {
        _root = Path.GetFullPath(root);
        _system = system;
        _defaults = settings.Defaults;
        _folders = settings.Folders;
        _rootIdentity = SafeFileSystem.TryGetFileIdentity(_root);
        var owned = new List<string>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in ownedRoots)
        {
            owned.AddRange(Spellings(_root, _rootIdentity, folder));
            if (SafeFileSystem.TryGetFileIdentity(folder) is { } identity && identity.Serial == _rootIdentity?.Item1)
            {
                ids.Add(identity.FileId);
            }
        }

        _owned = [.. owned];
        _ownedIds = ids;
        _systemTargets = [.. SystemTargets(_root, system).Where(t => _defaults.HasFlag(t.Bit))];
        _byPath = _folders.ToDictionary(f => Key(f.RelativePath), StringComparer.Ordinal);
        _byId = _folders.Where(f => f.FileId is not null).DistinctBy(f => f.FileId).ToDictionary(f => f.FileId!, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The system folders strictly below <paramref name="root"/>, spelled below it as written, however the root reaches them (a
    /// <c>subst</c> drive, a junction or a share of this computer). A root inside a system folder was chosen on purpose: it has none.
    /// </summary>
    public static IReadOnlyList<(SystemExclusions Bit, string Folder)> SystemTargets(string root, SystemFolders system)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(system);
        var full = Path.GetFullPath(root);
        var identity = SafeFileSystem.TryGetFileIdentity(full);
        var folders = new List<(SystemExclusions, string)>
        {
            (SystemExclusions.Windows, system.Windows),
            (SystemExclusions.ProgramFiles, system.ProgramFiles),
            (SystemExclusions.ProgramFiles, system.ProgramFilesX86),
            (SystemExclusions.ProgramData, system.ProgramData),
        };
        try
        {
            if (!string.IsNullOrWhiteSpace(system.UsersRoot) && Directory.Exists(system.UsersRoot))
            {
                folders.AddRange(Directory.EnumerateDirectories(system.UsersRoot).Select(p => (SystemExclusions.AppData, Path.Combine(p, "AppData"))));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Profiles that cannot be listed cannot be scanned either.
        }

        return [.. folders.Where(f => !string.IsNullOrWhiteSpace(f.Item2))
            .SelectMany(f => Spellings(full, identity, f.Item2).Select(s => (f.Item1, s)))
            .Where(f => PathPolicy.IsWithin(full, f.Item2, allowEqual: false))];
    }

    /// <summary><paramref name="folder"/> as written, as Windows resolves it, and as it is spelled below the root.</summary>
    private static List<string> Spellings(string root, (uint, string)? rootIdentity, string folder)
    {
        var forms = new List<string> { folder };
        if (SafeFileSystem.TryGetFinalPath(folder) is { } final)
        {
            forms.Add(final);
        }

        if (rootIdentity is null)
        {
            return forms;
        }

        foreach (var form in forms.ToArray())
        {
            for (var above = Path.GetDirectoryName(form); above is not null; above = Path.GetDirectoryName(above))
            {
                if (SafeFileSystem.TryGetFileIdentity(above) == rootIdentity)
                {
                    forms.Add(Path.Combine(root, Path.GetRelativePath(above, form)));
                }
            }
        }

        return forms;
    }

    public static ExclusionPlan Create(string root, ExclusionSettings settings, SystemFolders system, IEnumerable<string> ownedRoots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(ownedRoots);
        return new ExclusionPlan(root, ownedRoots, settings, system);
    }

    /// <summary>Verdict for a folder below the root (the root itself is never excluded: choosing it was the user's decision).</summary>
    /// <param name="fileId">The folder's file id as the listing reported it, or null where the file system has none.</param>
    public ExclusionMatch Check(string folder, string? fileId)
    {
        if (_owned.Any(o => PathPolicy.IsWithin(o, folder)) || (fileId is not null && _ownedIds.Contains(fileId)))
        {
            return new ExclusionMatch(ExclusionVerdict.Excluded, "own");
        }

        if (SystemMatch(folder) is var system and not SystemExclusions.None)
        {
            return new ExclusionMatch(ExclusionVerdict.Excluded, "sys:" + (int)system);
        }

        if (_folders.Count == 0)
        {
            return default;
        }

        if (_byPath.TryGetValue(Key(Path.GetRelativePath(_root, folder)), out var at))
        {
            return at.FileId is not null && fileId is not null && !string.Equals(at.FileId, fileId, StringComparison.OrdinalIgnoreCase)
                ? new ExclusionMatch(ExclusionVerdict.Unverified, at.Id.ToString("D"))
                : new ExclusionMatch(ExclusionVerdict.Excluded, at.Id.ToString("D"));
        }

        // A renamed or moved excluded folder: the same folder, so it stays excluded.
        return fileId is not null && _byId.TryGetValue(fileId, out var moved)
            ? new ExclusionMatch(ExclusionVerdict.Excluded, moved.Id.ToString("D"))
            : default;
    }

    /// <summary>True when <paramref name="path"/> or a folder between it and the root is left out (by path; used where no listing is at hand).</summary>
    public bool Ignores(string path)
    {
        for (var current = path; current is not null && PathPolicy.IsWithin(_root, current, allowEqual: false); current = Path.GetDirectoryName(current))
        {
            if (Check(current, null).Verdict != ExclusionVerdict.None)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a folder lies in an excluded one, however it is written: used where a path comes from the user or an operation record
    /// and not from a listing of the root (file operation destinations).
    /// </summary>
    public bool Excludes(string folder)
    {
        foreach (var form in Spellings(_root, _rootIdentity, Path.GetFullPath(folder)))
        {
            for (var current = form; current is not null && PathPolicy.IsWithin(_root, current, allowEqual: false); current = Path.GetDirectoryName(current))
            {
                if (Check(current, SafeFileSystem.TryGetFileIdentity(current)?.FileId).Verdict != ExclusionVerdict.None)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private SystemExclusions SystemMatch(string folder) =>
        _systemTargets.FirstOrDefault(t => PathPolicy.IsWithin(t.Folder, folder)).Bit;

    private static string Key(string relative) => relative.Trim().Trim('\\').ToUpperInvariant();
}
