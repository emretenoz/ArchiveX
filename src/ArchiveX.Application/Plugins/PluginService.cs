using System.Collections.Concurrent;
using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Plugin;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Plugins;

/// <summary>What the Plugins page shows for one plugin.</summary>
public enum PluginStatus
{
    Disabled,
    Enabled,
    Loading,
    Active,
    Unloading,
    Failed,
    Incompatible,
    Invalid,
    NeedsApproval,
    RemovedDataKept,
    RemovalIncomplete,
}

public sealed record PluginInfo(
    PluginRecord Record,
    PluginManifest? Manifest,
    IReadOnlyList<ManifestProblem> ManifestProblems,
    CompatibilityResult? Compatibility,
    PluginStatus Status,
    long DataBytes);

/// <summary>Result of inspecting a package the user picked. Nothing is installed until <see cref="PluginService.InstallAsync"/>.</summary>
public sealed record PluginInstallPreview(
    Guid Token,
    PluginManifest? Manifest,
    IReadOnlyList<ManifestProblem> ManifestProblems,
    PackageError? PackageError,
    CompatibilityResult? Compatibility,
    string? PackageSha256,
    int FileCount,
    long TotalBytes,
    bool IsUpdate,
    string? InstalledVersion,
    bool IsDowngradeOrSame,
    IReadOnlyList<string> AddedPermissions)
{
    /// <summary>Check #2 (CHECK2-010): the publisher named by the installed version (null for a new install).</summary>
    public string? InstalledPublisher { get; init; }

    /// <summary>An update whose publisher differs from the installed one: grants are not carried over and it starts disabled.</summary>
    public bool PublisherChanged => IsUpdate && Manifest is not null && InstalledPublisher is not null
        && !string.Equals(InstalledPublisher, Manifest.Publisher, StringComparison.Ordinal);

    /// <summary>
    /// Check #2 safety re-audit (round 4, 010): the publisher named by a plugin with this id that was removed with its data kept (empty
    /// when its manifest cannot be read; null when there is no such plugin).
    /// </summary>
    public string? KeptDataPublisher { get; init; }

    /// <summary>
    /// The package names another publisher than the plugin whose data was kept. Publishers are not signed, so the kept data is not
    /// handed to it: the install is refused until the kept data is deleted.
    /// </summary>
    public bool KeptDataPublisherChanged => Manifest is not null && KeptDataPublisher is not null
        && !string.Equals(KeptDataPublisher, Manifest.Publisher, StringComparison.Ordinal);

    public bool CanInstall => Manifest is not null && PackageError is null && ManifestProblems.Count == 0 && Compatibility is { IsCompatible: true } && !IsDowngradeOrSame
        && !KeptDataPublisherChanged;
}

public enum PluginRemovalResult
{
    Removed,
    RemovedDataKept,
    Incomplete,
    NotFound,
}

public enum PluginEnableResult
{
    Enabled,
    Refused,
    Failed,
}

/// <summary>
/// Plugin lifecycle and the session broker (ADR-132/133): Plan → Inspect → Validate → Preview → Approve → Stage → Verify → registered
/// (disabled) → enabled only by a separate user action with explicit permission grants. Every session is opened here, after the gate
/// and an integrity check of the installed files, in the restricted host; every answer is validated here before it reaches the catalog
/// or a file. Failures are recorded (redacted) and repeated failures quarantine the plugin. Plugin code never runs during discovery,
/// inspection, installation, listing or start-up.
/// </summary>
public sealed class PluginService : IDisposable
{
    public const int MaxConcurrentHosts = 2;
    public const int FailureHistory = 20;
    public const int QuarantineFailures = 3;
    public static readonly TimeSpan QuarantineWindow = TimeSpan.FromMinutes(10);
    public const long MaxDataBytes = 256L * 1024 * 1024;

    private readonly IPluginRegistryStore _store;
    private readonly IPluginSandbox _sandbox;
    private readonly IPluginHostLauncher _launcher;
    private readonly IPluginCatalog _catalog;
    private readonly IClock _clock;
    private readonly ILogger<PluginService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _hosts = new(MaxConcurrentHosts, MaxConcurrentHosts);
    private readonly ConcurrentDictionary<Guid, PendingPackage> _previews = new();
    private readonly ConcurrentDictionary<string, PluginSessionHandle> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginStatus> _transient = new(StringComparer.Ordinal);

    public PluginService(IAppPaths paths, IPluginRegistryStore store, IPluginSandbox sandbox, IPluginHostLauncher launcher, IPluginCatalog catalog, IClock clock,
        ILogger<PluginService> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Layout = PluginLayout.For(paths.Root);
        _store = store;
        _sandbox = sandbox;
        _launcher = launcher;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    public PluginLayout Layout { get; }

    public PluginDeadlines Deadlines { get; set; } = PluginDeadlines.Default;

    /// <summary>Raised (background thread) after any lifecycle or session change.</summary>
    public event EventHandler? Changed;

    private sealed record PendingPackage(string PrivateCopy, PluginPackageContents? Contents, PluginManifest? Manifest);

    // ------------------------------------------------------------------ discovery (registry + manifests only; no code is loaded)
    public async Task<IReadOnlyList<PluginInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return [.. registry.Plugins.OrderBy(p => p.Id, StringComparer.Ordinal).Select(Describe)];
    }

    public async Task<PluginInfo?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return registry.Find(id) is { } record ? Describe(record) : null;
    }

    private PluginInfo Describe(PluginRecord record)
    {
        var parsed = PluginManifestParser.Parse(Encoding.UTF8.GetBytes(record.ManifestJson));
        var compatibility = parsed.Manifest is { } m ? PluginCompatibility.Check(m.Contract) : null;
        var status = record.State switch
        {
            PluginInstallState.RemovalIncomplete => PluginStatus.RemovalIncomplete,
            PluginInstallState.RemovedDataKept => PluginStatus.RemovedDataKept,
            _ when !parsed.IsValid => PluginStatus.Invalid,
            _ when compatibility is { IsCompatible: false } => PluginStatus.Incompatible,
            _ when record.Quarantined => PluginStatus.Failed,
            _ when record.NeedsApproval => PluginStatus.NeedsApproval,
            _ when !record.Enabled => PluginStatus.Disabled,
            _ => _transient.TryGetValue(record.Id, out var t) ? t : PluginStatus.Enabled,
        };
        return new PluginInfo(record, parsed.Manifest, parsed.Problems, compatibility, status, DirectorySize(Layout.DataFolder(record.Id)));
    }

    private static long DirectorySize(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return 0;
            }

            long total = 0;
            var count = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 16 }))
            {
                total += file.Length;
                if (++count > 100_000)
                {
                    break; // bounded: a size is a report, not an inventory
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    // ------------------------------------------------------------------ install / update: inspect → preview → approve
    /// <summary>
    /// Copies the picked package into a private staging file (so a file swapped after the preview cannot be installed), inspects it and
    /// returns what it is. No code is loaded or run.
    /// </summary>
    public async Task<PluginInstallPreview> PreviewPackageAsync(string packagePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packagePath);
        Directory.CreateDirectory(Layout.Staging);
        var token = Guid.NewGuid();
        var copy = Path.Combine(Layout.Staging, token.ToString("N") + PluginPackage.FileExtension);
        try
        {
            await using (var source = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan | FileOptions.Asynchronous))
            {
                if (source.Length > PluginPackage.MaxPackageBytes)
                {
                    throw new PluginPackageException(PackageError.TooLarge);
                }

                await using var target = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }

            var contents = await Task.Run(() => PluginPackage.Inspect(copy, cancellationToken), cancellationToken).ConfigureAwait(false);
            var parsed = PluginManifestParser.Parse(contents.ManifestBytes);
            var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            PackageError? packageError = null;
            if (parsed.Manifest is { } manifest)
            {
                try
                {
                    PluginPackage.RequireEntryAssembly(contents, manifest);
                }
                catch (PluginPackageException ex)
                {
                    packageError = ex.Error;
                }
            }

            var existing = parsed.Manifest is { } mf ? registry.Find(mf.Id) : null;
            var installed = existing is { State: PluginInstallState.Installed } ? existing : null;
            var installedManifest = installed is null ? null : PluginManifestParser.Parse(Encoding.UTF8.GetBytes(installed.ManifestJson)).Manifest;
            var downgrade = installed is not null && parsed.Manifest is { } nm && PluginVersion.TryParse(installed.Version) is { } iv && nm.Version.CompareTo(iv) <= 0;
            var added = parsed.Manifest is { } newManifest
                ? newManifest.DeclaredPermissions.Where(p => installedManifest is null || !installedManifest.Declares(p)).ToArray()
                : [];
            _previews[token] = new PendingPackage(copy, contents, parsed.Manifest);
            return new PluginInstallPreview(token, parsed.Manifest, parsed.Problems, packageError, parsed.Manifest is { } c ? PluginCompatibility.Check(c.Contract) : null,
                contents.PackageSha256, contents.Files.Count, contents.TotalBytes, installed is not null, installed?.Version, downgrade, installed is null ? [] : added)
            {
                InstalledPublisher = installedManifest?.Publisher,
                KeptDataPublisher = KeptDataPublisherOf(existing),
            };
        }
        catch (PluginPackageException ex)
        {
            TryDelete(copy);
            _logger.LogWarning("Plugin package refused: {Error}", ex.Error);
            return new PluginInstallPreview(token, null, [], ex.Error, null, null, 0, 0, false, null, false, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(copy);
            _logger.LogWarning("Plugin package could not be read: {Type}", ex.GetType().Name);
            return new PluginInstallPreview(token, null, [], PackageError.NotFound, null, null, 0, 0, false, null, false, []);
        }
    }

    private static string? KeptDataPublisherOf(PluginRecord? record) =>
        record is { State: PluginInstallState.RemovedDataKept }
            ? PluginManifestParser.Parse(Encoding.UTF8.GetBytes(record.ManifestJson)).Manifest?.Publisher ?? string.Empty
            : null;

    /// <summary>Forgets a preview the user did not approve (deletes the private copy).</summary>
    public void DiscardPreview(Guid token)
    {
        if (_previews.TryRemove(token, out var pending))
        {
            TryDelete(pending.PrivateCopy);
        }
    }

    /// <summary>
    /// Installs or updates from an approved preview: stage → verify every file → (update: stop sessions) → register atomically. A new
    /// plugin is registered disabled with no grants. An update keeps grants the new manifest still declares, never grants anything new,
    /// and stays disabled for review if a required permission is not granted. Old versions are removed only after the switch.
    /// </summary>
    public async Task<PluginRecord> InstallAsync(Guid token, CancellationToken cancellationToken = default)
    {
        if (!_previews.TryRemove(token, out var pending) || pending.Contents is null || pending.Manifest is null)
        {
            throw new InvalidOperationException("The package preview is no longer available; inspect the package again.");
        }

        var manifest = pending.Manifest;
        var contents = pending.Contents;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? staged = null;
        string? finalFolder = null;
        string? failed = null;
        try
        {
            if (!PluginCompatibility.Check(manifest.Contract).IsCompatible)
            {
                throw new PluginPackageException(PackageError.ManifestInvalid, "incompatible");
            }

            PluginPackage.RequireEntryAssembly(contents, manifest);
            var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var existing = registry.Find(manifest.Id);
            var installed = existing is { State: PluginInstallState.Installed } ? existing : null;
            if (installed is not null && PluginVersion.TryParse(installed.Version) is { } iv && manifest.Version.CompareTo(iv) <= 0)
            {
                throw new InvalidOperationException("Only a newer version can replace the installed one.");
            }

            if (existing is { State: PluginInstallState.RemovalIncomplete })
            {
                throw new InvalidOperationException("A previous removal of this plugin has not finished.");
            }

            // Round 4 (010): the kept data of a removed plugin is never handed to a package naming another publisher (unsigned).
            if (KeptDataPublisherOf(existing) is { } keptPublisher && !string.Equals(keptPublisher, manifest.Publisher, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The kept data of the removed plugin with this id belongs to another publisher. Delete that data first to install this package.");
            }

            // Stage: unpack into a fresh folder under staging, verify every byte against the inspected contents.
            staged = Path.Combine(Layout.Staging, Guid.NewGuid().ToString("N"));
            await Task.Run(() => PluginPackage.Extract(pending.PrivateCopy, staged, contents, cancellationToken), cancellationToken).ConfigureAwait(false);

            // Finalize: move the verified folder into place under a new name (never over an existing folder), verify again.
            var folder = manifest.Version + "-" + contents.PackageSha256[..12];
            finalFolder = Layout.PackageFolder(manifest.Id, folder);
            if (Directory.Exists(finalFolder))
            {
                PluginPackage.TryDeleteDirectory(finalFolder); // a leftover of an interrupted earlier install of this exact package
            }

            Directory.CreateDirectory(Layout.PluginPackagesFolder(manifest.Id));
            Directory.Move(staged, finalFolder);
            staged = null;
            PluginPackage.VerifyTree(finalFolder, contents.Files);
            Directory.CreateDirectory(Layout.DataFolder(manifest.Id));
            await _sandbox.PrepareAsync(manifest.Id, finalFolder, Layout.DataFolder(manifest.Id), cancellationToken).ConfigureAwait(false);

            PluginRecord record;
            var now = _clock.UtcNow;
            if (installed is not null)
            {
                await StopSessionsAsync(manifest.Id).ConfigureAwait(false);

                // Check #2 (CHECK2-010): publishers are not signed, so the id alone does not prove the update comes from the same author.
                // A package naming another publisher inherits nothing the user decided: no grants, not enabled, approval needed (its data
                // folder is kept, as for any update, and the preview said that the publisher changed).
                var installedPublisher = PluginManifestParser.Parse(Encoding.UTF8.GetBytes(installed.ManifestJson)).Manifest?.Publisher;
                var samePublisher = string.Equals(installedPublisher, manifest.Publisher, StringComparison.Ordinal);
                var granted = samePublisher ? installed.Granted.Where(manifest.Declares).ToArray() : [];
                var needsApproval = !samePublisher || manifest.RequiredPermissions.Any(r => !granted.Contains(r));
                record = installed with
                {
                    Version = manifest.Version.ToString(),
                    Folder = folder,
                    PackageSha256 = contents.PackageSha256,
                    ManifestJson = Encoding.UTF8.GetString(contents.ManifestBytes),
                    Files = contents.Files,
                    UpdatedUtc = now,
                    Granted = granted,
                    NeedsApproval = needsApproval,
                    Enabled = installed.Enabled && !needsApproval,
                };
            }
            else
            {
                record = new PluginRecord
                {
                    Id = manifest.Id,
                    Version = manifest.Version.ToString(),
                    Folder = folder,
                    PackageSha256 = contents.PackageSha256,
                    ManifestJson = Encoding.UTF8.GetString(contents.ManifestBytes),
                    Files = contents.Files,
                    InstalledUtc = now,
                    State = PluginInstallState.Installed,
                    Enabled = false,
                    Granted = [],
                    // A re-install over kept data starts from a clean failure history but keeps the data.
                };
            }

            await _store.SaveAsync(registry.With(record), cancellationToken).ConfigureAwait(false);
            finalFolder = null;
            if (installed is not null && installed.Folder != folder)
            {
                PluginPackage.TryDeleteDirectory(Layout.PackageFolder(installed.Id, installed.Folder));
            }

            _logger.LogInformation("Plugin {Kind}: {Version}", installed is null ? "installed" : "updated", record.Version);
            return record;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failed = ex is PluginPackageException package ? package.Error.ToString() : ex.GetType().Name;
            throw;
        }
        finally
        {
            if (staged is not null)
            {
                PluginPackage.TryDeleteDirectory(staged);
            }

            if (finalFolder is not null)
            {
                PluginPackage.TryDeleteDirectory(finalFolder);
            }

            TryDelete(pending.PrivateCopy);
            _gate.Release();
            if (failed is not null)
            {
                // A failed update is recorded in the history of the installed version, which stays exactly as it was.
                await RecordFailureAsync(manifest.Id, PluginFailureKind.UpdateFailed, failed, CancellationToken.None).ConfigureAwait(false);
            }

            OnChanged();
        }
    }

    // ------------------------------------------------------------------ enable / disable / grants
    /// <summary>
    /// Enables with exactly these grants (all required, any of the declared optional ones) after an integrity check and a trial
    /// initialization in the restricted host. A plugin that fails the trial stays disabled and the failure is recorded.
    /// </summary>
    public async Task<(PluginEnableResult Result, string? Detail)> EnableAsync(string id, IReadOnlyCollection<string> grants, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grants);
        PluginRecord candidate;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (registry.Find(id) is not { State: PluginInstallState.Installed } record)
            {
                return (PluginEnableResult.Refused, nameof(PluginRefusal.NotInstalled));
            }

            var manifest = PluginManifestParser.Parse(Encoding.UTF8.GetBytes(record.ManifestJson)).Manifest;
            if (manifest is null)
            {
                return (PluginEnableResult.Refused, "manifest");
            }

            if (!PluginCompatibility.Check(manifest.Contract).IsCompatible)
            {
                return (PluginEnableResult.Refused, nameof(PluginRefusal.NotCompatible));
            }

            if (PluginGate.ValidateGrants(manifest, grants) is { } problem)
            {
                return (PluginEnableResult.Refused, problem);
            }

            candidate = record with { Enabled = true, Granted = [.. grants.Distinct().Order(StringComparer.Ordinal)], NeedsApproval = false, Quarantined = false };
        }
        finally
        {
            _gate.Release();
        }

        // Trial: verify the files and initialize once in the restricted host with the new grants (no extension call).
        try
        {
            await using var session = await OpenAsync(candidate, null, [], cancellationToken).ConfigureAwait(false);
        }
        catch (PluginHostException ex)
        {
            return (PluginEnableResult.Failed, ex.Kind + ":" + ex.Detail);
        }

        await UpdateRecordAsync(id, r => r.State == PluginInstallState.Installed ? r with
        {
            Enabled = true,
            Granted = candidate.Granted,
            NeedsApproval = false,
            Quarantined = false,
        } : r, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Plugin enabled with {Count} permission(s)", candidate.Granted.Count);
        return (PluginEnableResult.Enabled, null);
    }

    /// <summary>Disables: no new calls are accepted, running calls are cancelled and the host processes are ended.</summary>
    public async Task DisableAsync(string id, CancellationToken cancellationToken = default)
    {
        await UpdateRecordAsync(id, r => r with { Enabled = false }, cancellationToken).ConfigureAwait(false);
        await StopSessionsAsync(id).ConfigureAwait(false);
        _logger.LogInformation("Plugin disabled");
    }

    /// <summary>Revokes optional grants (required ones cannot be revoked without disabling). Running sessions are ended.</summary>
    public async Task<bool> RevokeAsync(string id, string permission, CancellationToken cancellationToken = default)
    {
        var changed = false;
        await UpdateRecordAsync(id, r =>
        {
            var manifest = PluginManifestParser.Parse(Encoding.UTF8.GetBytes(r.ManifestJson)).Manifest;
            if (manifest is null || manifest.RequiredPermissions.Contains(permission) || !r.Granted.Contains(permission))
            {
                return r;
            }

            changed = true;
            return r with { Granted = [.. r.Granted.Where(g => g != permission)] };
        }, cancellationToken).ConfigureAwait(false);
        if (changed)
        {
            await StopSessionsAsync(id).ConfigureAwait(false);
        }

        return changed;
    }

    // ------------------------------------------------------------------ removal
    /// <summary>
    /// Removes the plugin's code (after ending its sessions). With <paramref name="removeData"/> also its data folder, its labels and its
    /// OS identity; otherwise the data stays and the plugin is listed as "removed, data kept". Never touches the user's files or any
    /// other catalog record. A removal that cannot finish (a file in use) is recorded and retried.
    /// </summary>
    public async Task<PluginRemovalResult> RemoveAsync(string id, bool removeData, CancellationToken cancellationToken = default)
    {
        // Check #2 final re-audit (RA-07): the removal intent (disabled, no grants) is persisted BEFORE the sessions are stopped. A call
        // that opened a session between "stop sessions" and the intent used to keep running while the code and data were deleted; now
        // a new call is refused by the gate, and a call already waiting for a host slot re-reads the registry and is refused too.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (registry.Find(id) is not { } record)
            {
                return PluginRemovalResult.NotFound;
            }

            // First persist the intent, so an interruption anywhere below is finished at the next start.
            var intent = record with { State = PluginInstallState.RemovalIncomplete, Enabled = false, Granted = [], RemoveData = removeData || record.RemoveData };
            await _store.SaveAsync(registry.With(intent), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        // Outside the gate: ending a session records its data-limit check, which takes the gate.
        await StopSessionsAsync(id).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if ((await _store.LoadAsync(cancellationToken).ConfigureAwait(false)).Find(id) is not { State: PluginInstallState.RemovalIncomplete } removing)
            {
                return PluginRemovalResult.NotFound;
            }

            return await FinishRemovalAsync(removing, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            OnChanged();
        }
    }

    /// <summary>Deletes the kept data of a removed plugin.</summary>
    public Task<PluginRemovalResult> DeleteDataAsync(string id, CancellationToken cancellationToken = default) => RemoveAsync(id, removeData: true, cancellationToken);

    private async Task<PluginRemovalResult> FinishRemovalAsync(PluginRecord removing, CancellationToken ct)
    {
        if (_sessions.ContainsKey(removing.Id))
        {
            // RA-07: never delete the code or data of a plugin that is still running; finished at the next start (or the next attempt).
            var registry0 = await _store.LoadAsync(ct).ConfigureAwait(false);
            await _store.SaveAsync(registry0.With(AppendFailure(removing, PluginFailureKind.RemovalFailed, "still-running")), ct).ConfigureAwait(false);
            _logger.LogWarning("Plugin removal deferred: a session is still running");
            return PluginRemovalResult.Incomplete;
        }

        var codeGone = await DeleteFolderAsync(Layout.PluginPackagesFolder(removing.Id), ct).ConfigureAwait(false);
        var dataGone = true;
        if (removing.RemoveData)
        {
            dataGone = await DeleteFolderAsync(Layout.DataFolder(removing.Id), ct).ConfigureAwait(false);
            if (dataGone)
            {
                await _catalog.DeletePluginLabelsAsync(removing.Id, ct).ConfigureAwait(false);
            }
        }

        var registry = await _store.LoadAsync(ct).ConfigureAwait(false);
        if (!codeGone || !dataGone)
        {
            var failed = AppendFailure(removing, PluginFailureKind.RemovalFailed, codeGone ? "data-in-use" : "code-in-use");
            await _store.SaveAsync(registry.With(failed), ct).ConfigureAwait(false);
            _logger.LogWarning("Plugin removal incomplete ({Part})", codeGone ? "data" : "code");
            return PluginRemovalResult.Incomplete;
        }

        await _sandbox.ReleaseAsync(removing.Id, ct).ConfigureAwait(false);
        if (removing.RemoveData)
        {
            await _store.SaveAsync(registry.Without(removing.Id), ct).ConfigureAwait(false);
            _logger.LogInformation("Plugin removed with its data");
            return PluginRemovalResult.Removed;
        }

        await _store.SaveAsync(registry.With(removing with { State = PluginInstallState.RemovedDataKept, Files = [] }), ct).ConfigureAwait(false);
        _logger.LogInformation("Plugin removed; its data was kept");
        return PluginRemovalResult.RemovedDataKept;
    }

    /// <summary>
    /// Waits between attempts to delete a plugin folder. A host that has just ended still holds its loaded files for a moment (the
    /// process is torn down after TerminateProcess returns), and a scanner may hold a file it is reading; a removal right after a run
    /// failed as "incomplete" under load (Check #2). A file that stays in use is still reported and retried at the next start.
    /// </summary>
    internal static TimeSpan[] DeleteRetryDelays { get; set; } =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(800)];

    private async Task<bool> DeleteFolderAsync(string folder, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= DeleteRetryDelays.Length)
                {
                    _logger.LogWarning("A plugin folder could not be deleted: {Type}", ex.GetType().Name);
                    return false;
                }
            }

            await Task.Delay(DeleteRetryDelays[attempt], ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ start-up recovery (no plugin code runs)
    /// <summary>
    /// Finishes interrupted removals, deletes staging leftovers (interrupted installs or updates; the registry still names the version
    /// that was complete) and pending label runs of interrupted classifier runs.
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken cancellationToken = default)
    {
        var actions = 0;
        if (Directory.Exists(Layout.Staging))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(Layout.Staging))
            {
                if (Directory.Exists(entry))
                {
                    PluginPackage.TryDeleteDirectory(entry);
                }
                else
                {
                    TryDelete(entry);
                }

                actions++;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            foreach (var record in registry.Plugins.Where(p => p.State == PluginInstallState.RemovalIncomplete).ToArray())
            {
                await FinishRemovalAsync(record, cancellationToken).ConfigureAwait(false);
                actions++;
            }

            // Package folders the registry does not name (an update interrupted after staging, before the switch).
            registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (Directory.Exists(Layout.Packages))
            {
                foreach (var pluginFolder in Directory.EnumerateDirectories(Layout.Packages))
                {
                    var id = Path.GetFileName(pluginFolder);
                    var record = registry.Find(id);
                    foreach (var versionFolder in Directory.EnumerateDirectories(pluginFolder))
                    {
                        if (record is not { State: PluginInstallState.Installed } || !string.Equals(Path.GetFileName(versionFolder), record.Folder, StringComparison.OrdinalIgnoreCase))
                        {
                            PluginPackage.TryDeleteDirectory(versionFolder);
                            actions++;
                        }
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        actions += await _catalog.DiscardPendingRunsAsync(cancellationToken).ConfigureAwait(false);
        if (actions > 0)
        {
            _logger.LogInformation("Plugin recovery: {Count} action(s)", actions);
        }

        return actions;
    }

    // ------------------------------------------------------------------ sessions (the broker)
    /// <summary>
    /// Opens a session for one extension call sequence. Refused (<see cref="PluginPermissionException"/>, logged and recorded) unless the
    /// gate allows the extension with <paramref name="permissions"/>. The installed files are verified first; then a restricted host is
    /// started and initialized with the user's grants.
    /// </summary>
    public async Task<PluginSessionHandle> OpenSessionAsync(string id, string extensionType, IReadOnlyCollection<string> permissions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        var registry = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        var record = registry.Find(id);
        var manifest = record is null ? null : PluginManifestParser.Parse(Encoding.UTF8.GetBytes(record.ManifestJson)).Manifest;
        if (PluginGate.Check(record, manifest, extensionType, permissions) is { } refusal)
        {
            _logger.LogWarning("Plugin call refused: {Reason} ({Extension})", refusal, extensionType);
            if (record is { State: PluginInstallState.Installed } && refusal is PluginRefusal.PermissionNotDeclared or PluginRefusal.PermissionNotGranted or PluginRefusal.ExtensionNotDeclared)
            {
                await RecordFailureAsync(id, PluginFailureKind.PermissionDenied, refusal.ToString(), cancellationToken).ConfigureAwait(false);
            }

            throw new PluginPermissionException(id, extensionType, refusal);
        }

        return await OpenAsync(record!, extensionType, permissions, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PluginSessionHandle> OpenAsync(PluginRecord record, string? extensionType, IReadOnlyCollection<string> permissions, CancellationToken ct)
    {
        var manifest = PluginManifestParser.Parse(Encoding.UTF8.GetBytes(record.ManifestJson)).Manifest
            ?? throw new PluginHostException(PluginFailureKind.LoadFailed, "manifest");
        await _hosts.WaitAsync(ct).ConfigureAwait(false);

        var handle = new PluginSessionHandle(this, record, manifest, extensionType);
        if (!_sessions.TryAdd(record.Id, handle))
        {
            _hosts.Release();
            throw new PluginPermissionException(record.Id, extensionType ?? "enable", PluginRefusal.Busy);
        }

        // Check #2 (CHECK2-009): the gate was checked before waiting for a host slot. A disable or revoke while this call waited is not
        // seen by StopSessionsAsync (the session was not registered yet), so the registry is read again now that it is: from here on a
        // disable or revoke stops this session, and anything decided before is applied here. The host starts with the grants read now.
        if (extensionType is not null)
        {
            PluginRecord? current;
            PluginManifest? currentManifest;
            try
            {
                current = (await _store.LoadAsync(ct).ConfigureAwait(false)).Find(record.Id);
                currentManifest = current is null ? null : PluginManifestParser.Parse(Encoding.UTF8.GetBytes(current.ManifestJson)).Manifest;
            }
            catch
            {
                // Check #2 final re-audit (RA-07): the session is registered and holds a host slot; a failing re-read must give both back.
                handle.StartFinished();
                await CloseAsync(handle).ConfigureAwait(false);
                throw;
            }

            var refusal = PluginGate.Check(current, currentManifest, extensionType, permissions);
            if (refusal is not null || current is null || !string.Equals(current.ManifestJson, record.ManifestJson, StringComparison.Ordinal))
            {
                handle.StartFinished();
                await CloseAsync(handle).ConfigureAwait(false);
                _logger.LogWarning("Plugin call refused after waiting for a host: {Reason} ({Extension})", refusal?.ToString() ?? "updated", extensionType);
                throw new PluginPermissionException(record.Id, extensionType, refusal ?? PluginRefusal.Busy);
            }

            record = current;
            handle.UseRecord(current);
        }

        SetTransient(record.Id, PluginStatus.Loading);
        // Round 4 (RA-07 residual): a disable, revoke, update or removal while the host is starting cancels the start (Revoke), and
        // StopSessionsAsync waits until this has settled (StartFinished, called before anything below that could wait for the gate).
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(ct, handle.StartCancellation);
        try
        {
            var folder = Layout.PackageFolder(record.Id, record.Folder);
            try
            {
                await Task.Run(() => PluginPackage.VerifyTree(folder, record.Files), starting.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is PluginPackageException or IOException or UnauthorizedAccessException)
            {
                throw new PluginHostException(PluginFailureKind.IntegrityFailed, "files-changed", ex);
            }

            Directory.CreateDirectory(Layout.DataFolder(record.Id));
            await _sandbox.PrepareAsync(record.Id, folder, Layout.DataFolder(record.Id), starting.Token).ConfigureAwait(false);
            var launch = new PluginLaunch(record.Id, record.Version, folder, Layout.DataFolder(record.Id), manifest.EntryAssembly, manifest.EntryType, record.Granted,
                [.. manifest.Extensions.Select(e => e.Type)]);
            var session = await _launcher.StartAsync(launch, Deadlines, starting.Token).ConfigureAwait(false);
            if (!handle.Attach(session))
            {
                // Revoked while the host started: that host never serves a call.
                session.Kill();
                await session.DisposeAsync().ConfigureAwait(false);
                throw new OperationCanceledException(handle.StartCancellation);
            }

            handle.StartFinished();
            SetTransient(record.Id, PluginStatus.Active);
            return handle;
        }
        catch (Exception ex) when (handle.IsRevoked && !ct.IsCancellationRequested)
        {
            handle.StartFinished();
            await CloseAsync(handle).ConfigureAwait(false);
            _logger.LogWarning("Plugin call refused: the plugin was disabled or removed while its host was starting ({Type})", ex.GetType().Name);
            throw new PluginPermissionException(record.Id, extensionType ?? "enable", PluginRefusal.NotEnabled);
        }
        catch (PluginHostException ex)
        {
            handle.StartFinished();
            await CloseAsync(handle).ConfigureAwait(false);
            await RecordFailureAsync(record.Id, ex.Kind, ex.Detail, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch
        {
            handle.StartFinished();
            await CloseAsync(handle).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Called by a handle when it ends (normally or not). Measures the plugin's data folder against its limit.</summary>
    internal async Task CloseAsync(PluginSessionHandle handle)
    {
        if (_sessions.TryRemove(new KeyValuePair<string, PluginSessionHandle>(handle.PluginId, handle)))
        {
            _hosts.Release();
            SetTransient(handle.PluginId, null);
            if (DirectorySize(Layout.DataFolder(handle.PluginId)) + _sandbox.ProfileBytes(handle.PluginId) > MaxDataBytes)
            {
                await RecordFailureAsync(handle.PluginId, PluginFailureKind.DataLimitExceeded, "data-folder", CancellationToken.None, quarantineNow: true).ConfigureAwait(false);
            }
        }
    }

    internal Task ReportSessionFailureAsync(string id, PluginHostException failure) => RecordFailureAsync(id, failure.Kind, failure.Detail, CancellationToken.None);

    /// <summary>Ends every session of the plugin at once (disable, revoke, update, removal).</summary>
    public async Task StopSessionsAsync(string id)
    {
        if (_sessions.TryGetValue(id, out var handle))
        {
            SetTransient(id, PluginStatus.Unloading);
            handle.Revoke();
            // Round 4 (RA-07 residual): a host that is still starting is not ended by Revoke (there is none to end yet); its start is
            // cancelled instead. Wait for that (bounded) before the session is dropped, so a removal never deletes the files of a
            // plugin whose host is still coming up, and that host never attaches.
            try
            {
                await handle.StartSettled.WaitAsync(Deadlines.Start + Deadlines.Initialize + Deadlines.CancelGrace + TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("A plugin host start did not settle in time after the plugin was stopped");
            }

            await CloseAsync(handle).ConfigureAwait(false);
        }
    }

    /// <summary>ArchiveX is closing: end every host (they also die with the job object if this does not run).</summary>
    public void StopAll()
    {
        foreach (var handle in _sessions.Values)
        {
            handle.Revoke();
        }
    }

    public bool IsActive(string id) => _sessions.ContainsKey(id);

    private void SetTransient(string id, PluginStatus? status)
    {
        if (status is { } s)
        {
            _transient[id] = s;
        }
        else
        {
            _transient.TryRemove(id, out _);
        }

        OnChanged();
    }

    // ------------------------------------------------------------------ failures and quarantine
    public async Task RecordFailureAsync(string id, PluginFailureKind kind, string detail, CancellationToken cancellationToken, bool quarantineNow = false)
    {
        var quarantined = false;
        await UpdateRecordAsync(id, r =>
        {
            if (r.State != PluginInstallState.Installed)
            {
                return r;
            }

            var next = AppendFailure(r, kind, detail);
            var since = _clock.UtcNow - QuarantineWindow;
            var recent = next.Failures.Count(f => f.Utc >= since && f.Kind is not (PluginFailureKind.PermissionDenied or PluginFailureKind.UpdateFailed or PluginFailureKind.RemovalFailed));
            if (next.Enabled && (quarantineNow || recent >= QuarantineFailures))
            {
                quarantined = true;
                next = next with { Enabled = false, Quarantined = true };
            }

            return next;
        }, cancellationToken).ConfigureAwait(false);
        _logger.LogWarning("Plugin failure recorded: {Kind} ({Detail})", kind, detail);
        if (quarantined)
        {
            _logger.LogWarning("Plugin disabled after repeated failures");
            await StopSessionsAsync(id).ConfigureAwait(false);
        }
    }

    private PluginRecord AppendFailure(PluginRecord record, PluginFailureKind kind, string detail) =>
        record with { Failures = [.. record.Failures.Append(new PluginFailure(_clock.UtcNow, kind, Redact(detail))).TakeLast(FailureHistory)] };

    /// <summary>
    /// Failure details are short codes from ArchiveX's own code. Anything that is not a code (a path, a message, plugin text) is replaced
    /// as a whole by <c>redacted</c> — not filtered character by character, which would still leak words such as a user name.
    /// </summary>
    internal static string Redact(string detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return "unspecified";
        }

        return detail.Length <= 64 && detail.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':') ? detail : "redacted";
    }

    private async Task UpdateRecordAsync(string id, Func<PluginRecord, PluginRecord> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var registry = await _store.LoadAsync(ct).ConfigureAwait(false);
            if (registry.Find(id) is { } record)
            {
                var next = change(record);
                if (!ReferenceEquals(next, record))
                {
                    await _store.SaveAsync(registry.With(next), ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }

        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        StopAll();
        _gate.Dispose();
        _hosts.Dispose();
        foreach (var pending in _previews.Values)
        {
            TryDelete(pending.PrivateCopy);
        }
    }
}

/// <summary>
/// One open plugin session: every call is checked against the gate again (a grant revoked or a plugin disabled since the session opened
/// stops it), inputs are restricted to what the grants allow and answers are validated before they are returned. A failure ends the
/// host process and is recorded.
/// </summary>
public sealed class PluginSessionHandle : IAsyncDisposable
{
    private readonly PluginService _owner;
    private PluginRecord _record;
    private readonly string? _extension;
    private readonly CancellationTokenSource _starting = new();
    private readonly TaskCompletionSource _settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IPluginHostSession? _session;
    private int _revoked;
    private long _exportChars;

    internal PluginSessionHandle(PluginService owner, PluginRecord record, PluginManifest manifest, string? extension)
    {
        _owner = owner;
        _record = record;
        Manifest = manifest;
        _extension = extension;
    }

    public string PluginId => _record.Id;

    public PluginManifest Manifest { get; }

    public IReadOnlyList<string> Granted => _record.Granted;

    public bool CanReadTags => _record.Granted.Contains(PluginPermissions.ReadTags);

    public PluginHostRestrictions? Restrictions => _session?.Restrictions;

    public int? ProcessId => _session?.ProcessId;

    /// <summary>
    /// Round 4 (RA-07): attaches the started host. False when the session was revoked while the host was starting (the caller ends that
    /// host; a revoke that came first found no host to end).
    /// </summary>
    internal bool Attach(IPluginHostSession session)
    {
        Interlocked.Exchange(ref _session, session);
        return Volatile.Read(ref _revoked) == 0;
    }

    /// <summary>Cancels a host start in progress when the session is revoked (disable, revoke, update, removal).</summary>
    internal CancellationToken StartCancellation => _starting.Token;

    /// <summary>Completes once opening this session has ended either way (attached, refused or failed): no host of it is starting.</summary>
    internal Task StartSettled => _settled.Task;

    internal void StartFinished() => _settled.TrySetResult();

    internal bool IsRevoked => Volatile.Read(ref _revoked) != 0;

    /// <summary>CHECK2-009: the record (grants) read again after the session was registered; set before the host starts.</summary>
    internal void UseRecord(PluginRecord record) => _record = record;

    internal void Revoke()
    {
        if (Interlocked.Exchange(ref _revoked, 1) == 0)
        {
            Volatile.Read(ref _session)?.Kill();
            try
            {
                _starting.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The session has already been disposed: nothing is starting.
            }
        }
    }

    public async Task<IReadOnlyList<ItemLabels>> ClassifyAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        Require(PluginExtensionTypes.MetadataClassifier, PluginPermissions.ReadItems, PluginPermissions.WriteLabels);
        if (items.Count is 0 or > ClassifierLimits.MaxItemsPerRequest)
        {
            throw new ArgumentOutOfRangeException(nameof(items));
        }

        var sent = PluginGate.Restrict(items, _record.Granted);
        var answer = await CallAsync(s => s.ClassifyAsync(sent, cancellationToken)).ConfigureAwait(false);
        return Validate(() => PluginOutputValidator.Labels(answer, sent));
    }

    public async Task<string> ExportBeginAsync(ExportInfo info, CancellationToken cancellationToken)
    {
        Require(PluginExtensionTypes.MetadataExporter, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var text = await CallAsync(s => s.ExportBeginAsync(info, cancellationToken)).ConfigureAwait(false);
        return Validate(() => PluginOutputValidator.ExportText(text, ref _exportChars));
    }

    public async Task<string> ExportItemsAsync(IReadOnlyList<CatalogItem> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        Require(PluginExtensionTypes.MetadataExporter, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var sent = PluginGate.Restrict(items, _record.Granted);
        var text = await CallAsync(s => s.ExportItemsAsync(sent, cancellationToken)).ConfigureAwait(false);
        return Validate(() => PluginOutputValidator.ExportText(text, ref _exportChars));
    }

    public async Task<string> ExportEndAsync(CancellationToken cancellationToken)
    {
        Require(PluginExtensionTypes.MetadataExporter, PluginPermissions.ReadItems, PluginPermissions.WriteExport);
        var text = await CallAsync(s => s.ExportEndAsync(cancellationToken)).ConfigureAwait(false);
        return Validate(() => PluginOutputValidator.ExportText(text, ref _exportChars));
    }

    /// <summary>Second check at call time: the session's own extension and the permissions the call needs.</summary>
    private void Require(string extension, params string[] permissions)
    {
        if (Volatile.Read(ref _revoked) != 0)
        {
            throw new PluginPermissionException(_record.Id, extension, PluginRefusal.NotEnabled);
        }

        if (_extension != extension || PluginGate.Check(_record, Manifest, extension, permissions) is { } refusal)
        {
            throw new PluginPermissionException(_record.Id, extension, _extension != extension ? PluginRefusal.ExtensionNotDeclared : PluginGate.Check(_record, Manifest, extension, permissions)!.Value);
        }
    }

    private async Task<T> CallAsync<T>(Func<IPluginHostSession, Task<T>> call)
    {
        var session = _session ?? throw new InvalidOperationException("The session is not started.");
        try
        {
            return await call(session).ConfigureAwait(false);
        }
        catch (PluginHostException ex)
        {
            if (Volatile.Read(ref _revoked) != 0)
            {
                throw new PluginPermissionException(_record.Id, _extension ?? string.Empty, PluginRefusal.NotEnabled);
            }

            session.Kill();
            await _owner.ReportSessionFailureAsync(_record.Id, ex).ConfigureAwait(false);
            throw;
        }
    }

    private T Validate<T>(Func<T> check)
    {
        try
        {
            return check();
        }
        catch (PluginHostException ex)
        {
            _session?.Kill();
            _ = _owner.ReportSessionFailureAsync(_record.Id, ex);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is { } session)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        await _owner.CloseAsync(this).ConfigureAwait(false);
        _settled.TrySetResult();
        _starting.Dispose();
    }
}
