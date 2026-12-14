using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Plugins;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Plugins;

/// <summary>
/// One AppContainer identity per plugin and data folder (ADR-130). The profile name is derived from the data root and the plugin id, so
/// test data folders never share an identity with the real profile and two plugins never share one. The plugin's SID is granted read and
/// execute on its package folder and modify on its data folder — nothing else under the data root, so the catalog, the vault, settings,
/// logs, other plugins' folders and the user's files stay out of reach of the host process (OS-enforced: the AppContainer token has no
/// access to anything that does not grant it, or ALL APPLICATION PACKAGES, explicitly).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class AppContainerPluginSandbox : IPluginSandbox
{
    private readonly string _root;
    private readonly ILogger<AppContainerPluginSandbox> _logger;

    public AppContainerPluginSandbox(IAppPaths paths, ILogger<AppContainerPluginSandbox> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _root = Path.GetFullPath(paths.Root);
        _logger = logger;
    }

    /// <summary>The AppContainer profile name: <c>ArchiveX.Plugin.</c> + 24 hex digits of SHA-256(data root | plugin id).</summary>
    public string ProfileName(string pluginId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(_root.ToUpperInvariant() + "|" + pluginId));
        return "ArchiveX.Plugin." + Convert.ToHexStringLower(hash)[..24];
    }

    public Task PrepareAsync(string pluginId, string packageFolder, string dataFolder, CancellationToken cancellationToken)
    {
        var sid = EnsureProfile(pluginId);
        Grant(packageFolder, sid, FileSystemRights.ReadAndExecute);
        Grant(dataFolder, sid, FileSystemRights.Modify | FileSystemRights.Synchronize);
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string pluginId, CancellationToken cancellationToken)
    {
        var hr = PluginNative.DeleteAppContainerProfile(ProfileName(pluginId));
        if (hr != 0)
        {
            _logger.LogWarning("Plugin AppContainer profile could not be deleted (0x{Code:X8})", hr);
        }

        return Task.CompletedTask;
    }

    public long ProfileBytes(string pluginId)
    {
        nint sid = 0, path = 0;
        try
        {
            if (PluginNative.DeriveAppContainerSidFromAppContainerName(ProfileName(pluginId), out sid) != 0
                || PluginNative.GetAppContainerFolderPath(SidText(sid), out path) != 0 || path == 0)
            {
                return 0;
            }

            var folder = Marshal.PtrToStringUni(path);
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return 0;
            }

            long total = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                total += file.Length;
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
        finally
        {
            Free(sid);
            if (path != 0)
            {
                Marshal.FreeCoTaskMem(path);
            }
        }
    }

    /// <summary>Creates the profile if needed and returns the container SID.</summary>
    public SecurityIdentifier EnsureProfile(string pluginId)
    {
        var name = ProfileName(pluginId);
        var hr = PluginNative.CreateAppContainerProfile(name, "ArchiveX plugin", "ArchiveX plugin host identity (Phase 17)", 0, 0, out var sid);
        if (hr == PluginNative.HResultAlreadyExists)
        {
            hr = PluginNative.DeriveAppContainerSidFromAppContainerName(name, out sid);
        }

        if (hr != 0)
        {
            throw new PluginHostException(PluginFailureKind.HostUnavailable, "appcontainer-0x" + hr.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
        }

        try
        {
            return new SecurityIdentifier(sid);
        }
        finally
        {
            PluginNative.FreeSid(sid);
        }
    }

    internal static void Grant(string folder, SecurityIdentifier sid, FileSystemRights rights)
    {
        var directory = new DirectoryInfo(folder);
        var acl = directory.GetAccessControl(AccessControlSections.Access);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
        {
            if (rule.IdentityReference.Equals(sid) && rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & rights) == rights
                && rule.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit))
            {
                return; // already granted
            }
        }

        acl.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(acl);
    }

    /// <summary>ALL APPLICATION PACKAGES (S-1-15-2-1): used only for the copy of the public host binaries.</summary>
    internal static SecurityIdentifier AllApplicationPackages { get; } = new("S-1-15-2-1");

    internal static nint DeriveSid(string profileName)
    {
        var hr = PluginNative.DeriveAppContainerSidFromAppContainerName(profileName, out var sid);
        return hr == 0 ? sid : throw new PluginHostException(PluginFailureKind.HostUnavailable, "appcontainer-sid");
    }

    internal static string SidText(nint sid) => new SecurityIdentifier(sid).Value;

    internal static void Free(nint sid)
    {
        if (sid != 0)
        {
            PluginNative.FreeSid(sid);
        }
    }

    internal static bool IsSupported => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
}
