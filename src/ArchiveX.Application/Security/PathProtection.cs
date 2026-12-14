using ArchiveX.Application.Abstractions;

namespace ArchiveX.Application.Security;

/// <summary>Where Windows keeps its own folders. Injected, so tests use folders of their own and never the real ones.</summary>
public sealed record SystemFolders(string Windows, string ProgramFiles, string ProgramFilesX86, string ProgramData, string UsersRoot, string LocalAppData)
{
    public static SystemFolders FromEnvironment()
    {
        static string Of(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        var profile = Of(Environment.SpecialFolder.UserProfile);
        return new SystemFolders(Of(Environment.SpecialFolder.Windows), Of(Environment.SpecialFolder.ProgramFiles),
            Of(Environment.SpecialFolder.ProgramFilesX86), Of(Environment.SpecialFolder.CommonApplicationData),
            Path.GetDirectoryName(profile) ?? string.Empty, Of(Environment.SpecialFolder.LocalApplicationData));
    }

    /// <summary>The folders whose files are never moved, renamed or removed (and never written into).</summary>
    public IEnumerable<string> Critical => new[] { Windows, ProgramFiles, ProgramFilesX86, ProgramData }.Where(p => !string.IsNullOrWhiteSpace(p));
}

public enum ProtectionKind
{
    None = 0,

    /// <summary>ArchiveX's data folder, vault or plugin sandbox folders.</summary>
    Owned = 1,

    /// <summary>Files Windows and installed programs need.</summary>
    Critical = 2,
}

/// <summary>
/// Says what a path is, by what it leads to and not only by how it is written: as written, as Windows resolves it (junctions,
/// symbolic links, <c>subst</c> drives, 8.3 names) and by the volume and file id of every existing folder on the way (a loopback
/// share or a second mount point of the same folder).
/// </summary>
public sealed class PathProtection
{
    private static readonly string[] CriticalRootFolders = ["Recovery", "Boot", "EFI", "System Volume Information", "$RECYCLE.BIN"];
    private static readonly string[] CriticalRootFiles = ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr"];
    private const string PluginSandboxPrefix = "archivex.plugin.";

    private readonly IAppPaths _paths;
    private readonly SystemFolders _system;

    public PathProtection(IAppPaths paths, SystemFolders system)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _system = system ?? throw new ArgumentNullException(nameof(system));
    }

    public SystemFolders System => _system;

    /// <summary>ArchiveX's own folders: the data folder, the vault and the existing plugin sandbox folders.</summary>
    public IReadOnlyList<string> OwnedRoots(string? vaultRoot)
    {
        var roots = new List<string> { _paths.Root, _paths.DefaultVaultDirectory };
        if (!string.IsNullOrWhiteSpace(vaultRoot))
        {
            roots.Add(vaultRoot);
        }

        var packages = PackagesFolder();
        try
        {
            if (packages is not null && Directory.Exists(packages))
            {
                roots.AddRange(Directory.EnumerateDirectories(packages, PluginSandboxPrefix + "*"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not listable: a sandbox folder is still recognised by its name in Classify.
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public ProtectionKind Classify(string path, string? vaultRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var candidate = Resolved.Of(path);
        // Plugin sandboxes are recognised by their folder name, so they are not listed for every file that is asked about.
        if (new[] { _paths.Root, _paths.DefaultVaultDirectory, vaultRoot }.Any(r => !string.IsNullOrWhiteSpace(r) && candidate.IsWithin(r))
            || IsPluginSandbox(candidate))
        {
            return ProtectionKind.Owned;
        }

        return _system.Critical.Any(candidate.IsWithin) || IsDriveRootSystemEntry(candidate) ? ProtectionKind.Critical : ProtectionKind.None;
    }

    private string? PackagesFolder() => string.IsNullOrWhiteSpace(_system.LocalAppData) ? null : Path.Combine(_system.LocalAppData, "Packages");

    private bool IsPluginSandbox(Resolved candidate)
    {
        if (PackagesFolder() is not { } packages)
        {
            return false;
        }

        foreach (var form in candidate.Forms)
        {
            if (PathPolicy.IsWithin(packages, form)
                && Path.GetRelativePath(packages, form).StartsWith(PluginSandboxPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Recovery, boot and page files at the top of a local drive (any drive), also through a share of this computer.</summary>
    private static bool IsDriveRootSystemEntry(Resolved candidate)
    {
        foreach (var form in candidate.Forms)
        {
            var root = Path.GetPathRoot(form);
            if (string.IsNullOrEmpty(root) || (root.StartsWith(@"\\", StringComparison.Ordinal) && !IsThisComputer(root)))
            {
                continue;
            }

            var parts = form[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && (CriticalRootFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase)
                || (parts.Length == 1 && CriticalRootFiles.Contains(parts[0], StringComparer.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsThisComputer(string uncRoot)
    {
        var host = uncRoot.TrimStart('\\').Split('\\')[0];
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1"
            || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A path in its written and resolved forms, with the identity of every existing folder from it up to the root.</summary>
    private sealed class Resolved
    {
        private readonly HashSet<(uint, string)> _chain = [];

        private Resolved(List<string> forms) => Forms = forms;

        public List<string> Forms { get; }

        public static Resolved Of(string path)
        {
            var full = Path.GetFullPath(path);
            var forms = new List<string> { full };

            // The longest existing part is resolved; a tail that does not exist yet (a copy's target) is appended to it.
            var tail = new Stack<string>();
            var current = full;
            string? final;
            while ((final = SafeFileSystem.TryGetFinalPath(current)) is null && Path.GetDirectoryName(current) is { } parent)
            {
                tail.Push(Path.GetFileName(current));
                current = parent;
            }

            if (final is not null)
            {
                forms.Add(tail.Aggregate(final, Path.Combine));
            }

            var result = new Resolved(forms);
            for (var folder = current; folder is not null; folder = Path.GetDirectoryName(folder))
            {
                if (SafeFileSystem.TryGetFileIdentity(folder) is { } identity)
                {
                    result._chain.Add(identity);
                }
            }

            return result;
        }

        public bool IsWithin(string root)
        {
            if (Forms.Any(f => PathPolicy.IsWithin(root, f)))
            {
                return true;
            }

            if (SafeFileSystem.TryGetFinalPath(root) is { } final && Forms.Any(f => PathPolicy.IsWithin(final, f)))
            {
                return true;
            }

            return SafeFileSystem.TryGetFileIdentity(root) is { } identity && _chain.Contains(identity);
        }
    }
}
