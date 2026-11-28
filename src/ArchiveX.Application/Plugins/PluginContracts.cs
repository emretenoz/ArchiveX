using ArchiveX.Plugin;

namespace ArchiveX.Application.Plugins;

// ------------------------------------------------------------------ persisted registry (<data root>\plugins\registry.json, ADR-134)

/// <summary>Installed state that survives restarts. Running state (loading, active) is never persisted.</summary>
public enum PluginInstallState
{
    /// <summary>Code installed; <see cref="PluginRecord.Enabled"/> says whether the user allowed it to run.</summary>
    Installed = 0,

    /// <summary>Code removed, the plugin's data (folder and labels) kept at the user's request.</summary>
    RemovedDataKept = 1,

    /// <summary>A removal could not finish (a file was in use); retried at the next start and from the Plugins page.</summary>
    RemovalIncomplete = 2,
}

/// <summary>Kinds of recorded plugin failures (history, quarantine, diagnostics). Details are codes, never paths or plugin text.</summary>
public enum PluginFailureKind
{
    LoadFailed = 1,
    InitializationFailed = 2,
    PluginError = 3,
    Crashed = 4,
    TimedOut = 5,
    InvalidOutput = 6,
    ProtocolViolation = 7,
    PermissionDenied = 8,
    Incompatible = 9,
    UpdateFailed = 10,
    RemovalFailed = 11,
    IntegrityFailed = 12,
    HostUnavailable = 13,
    DataLimitExceeded = 14,
}

public sealed record PluginFailure(DateTimeOffset Utc, PluginFailureKind Kind, string Detail);

public sealed record PluginRecord
{
    public required string Id { get; init; }

    public required string Version { get; init; }

    /// <summary>Folder name under <c>plugins\packages\&lt;id&gt;\</c> (never a path from the package).</summary>
    public required string Folder { get; init; }

    public required string PackageSha256 { get; init; }

    /// <summary>The manifest as installed (shown when the folder is missing; parsed again before each use).</summary>
    public required string ManifestJson { get; init; }

    public required IReadOnlyList<PluginFileRecord> Files { get; init; }

    public required DateTimeOffset InstalledUtc { get; init; }

    public DateTimeOffset? UpdatedUtc { get; init; }

    public PluginInstallState State { get; init; }

    public bool Enabled { get; init; }

    /// <summary>Permissions the user granted (always a subset of what the installed manifest declares).</summary>
    public IReadOnlyList<string> Granted { get; init; } = [];

    /// <summary>An update declared permissions the user has not approved yet: the plugin stays disabled until they are reviewed.</summary>
    public bool NeedsApproval { get; init; }

    /// <summary>Disabled by ArchiveX after repeated failures (crash-storm guard); the user must enable it again.</summary>
    public bool Quarantined { get; init; }

    /// <summary>Set with <see cref="PluginInstallState.RemovalIncomplete"/>: the user asked for the data to go too.</summary>
    public bool RemoveData { get; init; }

    public IReadOnlyList<PluginFailure> Failures { get; init; } = [];
}

public sealed record PluginRegistry(IReadOnlyList<PluginRecord> Plugins)
{
    public const int FormatVersion = 1;

    public static PluginRegistry Empty { get; } = new([]);

    public PluginRecord? Find(string id) => Plugins.FirstOrDefault(p => p.Id == id);

    public PluginRegistry With(PluginRecord record) =>
        new([.. Plugins.Where(p => p.Id != record.Id), record]);

    public PluginRegistry Without(string id) => new([.. Plugins.Where(p => p.Id != id)]);
}

/// <summary>Reads and writes the registry atomically (write temp → flush → replace, previous version kept as .bak).</summary>
public interface IPluginRegistryStore
{
    Task<PluginRegistry> LoadAsync(CancellationToken cancellationToken);

    Task SaveAsync(PluginRegistry registry, CancellationToken cancellationToken);
}

// ------------------------------------------------------------------ folders and OS restrictions (Infrastructure)

/// <summary>The plugin folders under the data root. Nothing here is inside the application package or its executable folder.</summary>
public sealed record PluginLayout(string Root)
{
    public string Packages => Path.Combine(Root, "packages");

    public string Data => Path.Combine(Root, "data");

    public string Staging => Path.Combine(Root, "staging");

    public string Runtime => Path.Combine(Root, "runtime");

    public string RegistryFile => Path.Combine(Root, "registry.json");

    public string PackageFolder(string id, string folder) => Path.Combine(Packages, id, folder);

    public string PluginPackagesFolder(string id) => Path.Combine(Packages, id);

    public string DataFolder(string id) => Path.Combine(Data, id);

    public static PluginLayout For(string dataRoot) => new(Path.Combine(dataRoot, "plugins"));
}

/// <summary>What the OS actually applied to a plugin host process (diagnostics, tests).</summary>
public sealed record PluginHostRestrictions(bool AppContainer, bool NoCapabilities, bool InJob, bool ChildProcessesBlocked, long MemoryLimitBytes);

/// <summary>
/// Prepares the per-plugin OS identity (an AppContainer profile; its SID is the only principal granted access to the plugin's package
/// folder (read/execute) and data folder (modify)) and removes it again.
/// </summary>
public interface IPluginSandbox
{
    /// <summary>Creates (or reuses) the plugin's AppContainer and grants it the folders. Idempotent.</summary>
    Task PrepareAsync(string pluginId, string packageFolder, string dataFolder, CancellationToken cancellationToken);

    /// <summary>Deletes the plugin's AppContainer profile and its grant on the shared runtime folder. Idempotent.</summary>
    Task ReleaseAsync(string pluginId, CancellationToken cancellationToken);

    /// <summary>
    /// Check #2 (CHECK2-028): bytes the plugin's sandbox profile holds outside its data folder (the AppContainer's own folder under
    /// %LOCALAPPDATA%\Packages, which the plugin can write). Counted against the same data limit. 0 when there is none.
    /// </summary>
    long ProfileBytes(string pluginId) => 0;
}

/// <summary>Everything needed to start one restricted host for one plugin.</summary>
public sealed record PluginLaunch(
    string PluginId,
    string PluginVersion,
    string PackageFolder,
    string DataFolder,
    string EntryAssembly,
    string EntryType,
    IReadOnlyList<string> Granted,
    IReadOnlyList<string> Extensions);

/// <summary>Starts plugin host processes (Infrastructure: AppContainer + job object + no child processes).</summary>
public interface IPluginHostLauncher
{
    /// <summary>Starts a host, waits for its Hello and sends Initialize. Throws <see cref="PluginHostException"/>.</summary>
    Task<IPluginHostSession> StartAsync(PluginLaunch launch, PluginDeadlines deadlines, CancellationToken cancellationToken);
}

/// <summary>Deadlines per call; the host process is ended when one passes (plus a short grace for a requested cancel).</summary>
public sealed record PluginDeadlines(TimeSpan Start, TimeSpan Initialize, TimeSpan Call, TimeSpan CancelGrace)
{
    public static PluginDeadlines Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2));
}

/// <summary>
/// One running host. Answers are raw (unvalidated): <see cref="PluginBroker"/> validates them. Cancellation sends a Cancel frame and
/// ends the process if the plugin does not stop within the grace period. Any protocol violation ends the process.
/// </summary>
public interface IPluginHostSession : IAsyncDisposable
{
    int ProcessId { get; }

    PluginHostRestrictions Restrictions { get; }

    bool IsAlive { get; }

    Task<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken);

    Task<string> ExportBeginAsync(ExportInfo info, CancellationToken cancellationToken);

    Task<string> ExportItemsAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken);

    Task<string> ExportEndAsync(CancellationToken cancellationToken);

    /// <summary>Ends the process at once (disable, removal, shutdown).</summary>
    void Kill();
}

/// <summary>A plugin call failed. <see cref="Kind"/> is recorded; <see cref="Detail"/> is a short code, never plugin text or a path.</summary>
public sealed class PluginHostException : Exception
{
    public PluginHostException()
    {
    }

    public PluginHostException(string message)
        : base(message)
    {
    }

    public PluginHostException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public PluginHostException(PluginFailureKind kind, string detail, Exception? inner = null)
        : base("Plugin " + kind + ": " + detail, inner)
    {
        Kind = kind;
        Detail = detail;
    }

    public PluginFailureKind Kind { get; } = PluginFailureKind.PluginError;

    public string Detail { get; } = string.Empty;
}

/// <summary>A call was refused at the ArchiveX boundary (not enabled, extension not declared, permission not declared or not granted).</summary>
public sealed class PluginPermissionException : Exception
{
    public PluginPermissionException()
    {
    }

    public PluginPermissionException(string message)
        : base(message)
    {
    }

    public PluginPermissionException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public PluginPermissionException(string pluginId, string what, PluginRefusal reason)
        : base($"Plugin call refused ({reason}): {what}")
    {
        PluginId = pluginId;
        What = what;
        Reason = reason;
    }

    public string PluginId { get; } = string.Empty;

    public string What { get; } = string.Empty;

    public PluginRefusal Reason { get; }
}

public enum PluginRefusal
{
    NotInstalled,
    NotEnabled,
    NotCompatible,
    ExtensionNotDeclared,
    PermissionNotDeclared,
    PermissionNotGranted,
    Quarantined,
    NeedsApproval,
    Busy,
}

// ------------------------------------------------------------------ catalog side (Infrastructure: SqlitePluginCatalog, schema 11)

/// <summary>Which items a plugin run covers: the whole library (not in Trash), or one manual collection, or one tag.</summary>
public sealed record PluginItemScope(Guid? CollectionId = null, Guid? TagId = null)
{
    public static PluginItemScope All { get; } = new();
}

public sealed record PluginLabelCount(string Label, long Items);

/// <summary>A plugin label shown on an item (with the plugin that produced it; the plugin may be removed with its data kept).</summary>
public sealed record ItemPluginLabel(string PluginId, string Label);

/// <summary>
/// The only catalog access plugin features have: bounded pages of item metadata (no paths, no content, no GPS), and the plugin-label
/// tables. A run's labels are written as pending rows and become visible in one transaction when the run completes; a failed or
/// cancelled run's rows are deleted. Plugins never receive a connection or SQL.
/// </summary>
public interface IPluginCatalog
{
    Task<long> CountItemsAsync(PluginItemScope scope, CancellationToken cancellationToken);

    /// <summary>Items in id order after <paramref name="afterId"/>; tags are filled only when <paramref name="includeTags"/>.</summary>
    Task<IReadOnlyList<CatalogItem>> ReadItemsAsync(PluginItemScope scope, Guid? afterId, int limit, bool includeTags, CancellationToken cancellationToken);

    Task StartLabelRunAsync(string pluginId, Guid runId, DateTimeOffset utc, CancellationToken cancellationToken);

    /// <summary>Writes one validated batch of a pending run (one transaction).</summary>
    Task AddLabelsAsync(string pluginId, Guid runId, IReadOnlyList<ItemLabels> labels, CancellationToken cancellationToken);

    /// <summary>Makes the run's labels the plugin's labels and deletes the previous ones (one transaction).</summary>
    Task CompleteLabelRunAsync(string pluginId, Guid runId, DateTimeOffset utc, CancellationToken cancellationToken);

    /// <summary>Deletes a pending run's rows (failure, cancellation, recovery).</summary>
    Task DiscardLabelRunAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>Deletes pending runs left by an interrupted session (start-up recovery).</summary>
    Task<int> DiscardPendingRunsAsync(CancellationToken cancellationToken);

    Task DeletePluginLabelsAsync(string pluginId, CancellationToken cancellationToken);

    Task<(long Items, IReadOnlyList<PluginLabelCount> Top)> ReadLabelSummaryAsync(string pluginId, int top, CancellationToken cancellationToken);

    Task<IReadOnlyList<ItemPluginLabel>> ReadItemLabelsAsync(Guid itemId, CancellationToken cancellationToken);
}
