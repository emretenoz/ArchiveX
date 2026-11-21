namespace ArchiveX.Plugin;

/// <summary>
/// The entry point of a plugin: the type named in the manifest (<c>entryPoint.type</c>). It needs a public parameterless
/// constructor. The host creates one instance per session, calls <see cref="InitializeAsync"/> once, then the extension methods,
/// then <see cref="IAsyncDisposable.DisposeAsync"/> when the session ends normally. A session can also end without dispose (the
/// plugin is disabled, times out or ArchiveX closes): the host process is then ended by Windows. Do not rely on dispose for
/// durability; write your data files completely before returning from a call.
/// </summary>
public interface IArchiveXPlugin : IAsyncDisposable
{
    /// <summary>
    /// Called once before any extension call. Throwing, or not returning before the initialization deadline (10 s), fails the
    /// session; ArchiveX records the failure and does not call the plugin.
    /// </summary>
    ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken);
}

/// <summary>What the host tells a plugin about its session. Values only; no service of ArchiveX is reachable through it.</summary>
public interface IPluginContext
{
    /// <summary>The plugin id from the manifest.</summary>
    string PluginId { get; }

    /// <summary>The plugin version from the manifest.</summary>
    string PluginVersion { get; }

    /// <summary>The contract version of the host (<c>Major.Minor</c>); at least what the manifest asked for.</summary>
    string HostContractVersion { get; }

    /// <summary>The permissions the user granted (a subset of what the manifest declares). Calls that need others never arrive.</summary>
    IReadOnlySet<string> GrantedPermissions { get; }

    /// <summary>
    /// A folder only this plugin can write to (settings, caches). It survives updates and disable; it is deleted only when the user
    /// removes the plugin together with its data. Keep it small: ArchiveX reports its size and disables a plugin whose folder exceeds
    /// the documented limit.
    /// </summary>
    string DataDirectory { get; }
}
