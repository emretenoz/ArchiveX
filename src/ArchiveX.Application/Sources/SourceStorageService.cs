using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Sources;

/// <summary>What a check of one source did.</summary>
public sealed record SourceCheckOutcome(Source Source, SourceCheck Check, SourceStateChange Change)
{
    /// <summary>The storage was found under another path and verified; catalogued paths are being rewritten.</summary>
    public string? RelocatedTo { get; init; }

    /// <summary>A scan was queued because the storage came back.</summary>
    public bool ScanQueued { get; init; }
}

/// <summary>What pointing a source at another folder would mean (shown before the user confirms).</summary>
public sealed record RelocationCheck(Guid SourceId, string NewRoot, StorageProbe Probe, IdentityMatch Match)
{
    /// <summary>
    /// Safety re-audit SR-01: the volume matches but a folder file id is missing on one side, and the new place is not the registered
    /// path — so the folder cannot be told apart from any other folder on that volume.
    /// </summary>
    public bool FolderIdMissing { get; init; }

    /// <summary>ArchiveX may relocate without asking only when the identity is verified (for another path: with both folder ids).</summary>
    public bool NeedsConfirmation => FolderIdMissing || Match is not (IdentityMatch.Verified or IdentityMatch.NotRecorded);
}

/// <summary>RA-01: a removed folder that came back through ArchiveX Trash, with the state its path is in now.</summary>
public sealed record RestoredFolder(Guid SourceId, string RootPath, int ItemsBack, SourceState State)
{
    /// <summary>Set when the folder was found under another drive letter or mount point and re-associated (verified identity).</summary>
    public string? RelocatedTo { get; init; }

    /// <summary>The folder is back but not where it was registered: the user locates it (Referenced Folders, or Locate in Trash).</summary>
    public bool NeedsLocating => State is not SourceState.Available && RelocatedTo is null;
}

/// <summary>RA-01: what restoring from ArchiveX Trash did. Restoring changes the catalog only, never files on disk.</summary>
public sealed record TrashRestoreReport(int Restored, int FilesInRecycleBin, IReadOnlyList<RestoredFolder> Folders)
{
    /// <summary>Removed folders that could not come back, with the reason (their items stay in Trash).</summary>
    public IReadOnlyList<string> Refused { get; init; } = [];

    /// <summary>ADR-171: items that stay in Trash because their folders are excluded.</summary>
    public int ExcludedItems { get; init; }
}

/// <summary>Raised when a source's state changed (background thread).</summary>
public sealed class SourceStateChangedEventArgs(Guid sourceId, SourceState previous, SourceState current) : EventArgs
{
    public Guid SourceId { get; } = sourceId;

    public SourceState Previous { get; } = previous;

    public SourceState Current { get; } = current;
}

/// <summary>
/// Multi-storage orchestration (Phase 15, ADR-107…ADR-111): checks a source's storage, records what it found, lifts files back to
/// Available and queues a reconciling scan when storage returns, finds a disconnected volume under another drive letter and
/// re-associates the source when its identity is verified, and runs user-confirmed relocations and removals. It never deletes a
/// file, never marks anything deleted, and never attaches a source to storage whose identity is not verified without the user.
/// </summary>
public sealed class SourceStorageService
{
    private readonly ISourceService _sources;
    private readonly ISourceStateStore _store;
    private readonly IStorageInspector _inspector;
    private readonly IJobScheduler _scheduler;
    private readonly IClock _clock;
    private readonly ILogger<SourceStorageService> _logger;
    private readonly ILibraryCatalog? _catalog;

    public SourceStorageService(ISourceService sources, ISourceStateStore store, IStorageInspector inspector, IJobScheduler scheduler, IClock clock,
        ILogger<SourceStorageService> logger, ILibraryCatalog? catalog = null)
    {
        _catalog = catalog;
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event EventHandler<SourceStateChangedEventArgs>? StateChanged;

    /// <summary>Checks one source now. Bounded by the storage-class timeout; never throws for unreachable storage.</summary>
    public async Task<SourceCheckOutcome?> CheckAsync(Guid sourceId, bool queueScanOnReconnect = true, CancellationToken cancellationToken = default)
    {
        var source = await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false);
        if (source is null || source.IsRemoved || !source.IsEnabled)
        {
            return null;
        }

        var probe = await _inspector.ProbeAsync(source.RootPath, cancellationToken).ConfigureAwait(false);
        var check = SourceStateRules.Evaluate(source, probe);

        if (!check.CanScan && source.RelocatingFrom is null && source.StorageClass != StorageClass.Network && !source.Identity.IsEmpty)
        {
            var found = await FindElsewhereAsync(source, cancellationToken).ConfigureAwait(false);
            if (found is { Match: IdentityMatch.Verified } verified)
            {
                // The same volume and the same folder under another drive letter or mount point: re-associate (ADR-109).
                await _store.BeginRelocationAsync(source.Id, verified.Path, SourceStateRules.Merge(source.Identity, verified.Probe.Identity),
                    verified.Probe.Facts.MountPoint, automatic: true, cancellationToken).ConfigureAwait(false);
                var relocated = SourceStateRules.Evaluate(source with { RootPath = verified.Path }, verified.Probe);
                var moved = await RecordAsync(source, relocated, cancellationToken).ConfigureAwait(false);
                await QueueScanAsync(source, JobPriority.Normal, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Source {Id} found under another path and re-associated", source.Id);
                return new SourceCheckOutcome(source, relocated, moved) { RelocatedTo = verified.Path, ScanQueued = true };
            }

            if (found is { } offer)
            {
                check = check with { CandidatePath = offer.Path };
            }
        }

        var change = await RecordAsync(source, check, cancellationToken).ConfigureAwait(false);
        var scanQueued = false;
        if (check.CanScan && change.Previous is not (SourceState.Available or SourceState.Unknown))
        {
            await _store.SetLocationAvailabilityAsync(source.Id, SourceStateRules.RestorableOnReconnect(change.Previous), AvailabilityStatus.Available,
                cancellationToken).ConfigureAwait(false);
            if (queueScanOnReconnect)
            {
                await QueueScanAsync(source, JobPriority.Normal, cancellationToken).ConfigureAwait(false);
                scanQueued = true;
            }
        }

        return new SourceCheckOutcome(source, check, change) { ScanQueued = scanQueued };
    }

    /// <summary>What relocating <paramref name="sourceId"/> to <paramref name="newRoot"/> would mean; nothing is changed.</summary>
    public async Task<RelocationCheck> CheckRelocationAsync(Guid sourceId, string newRoot, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newRoot);
        var source = await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
        var probe = await _inspector.ProbeAsync(newRoot, cancellationToken).ConfigureAwait(false);
        var match = probe.IsReachable ? StorageIdentities.Compare(source.Identity, probe.Identity) : IdentityMatch.Unknown;
        var otherPath = !string.Equals(PathKey.From(source.RootPath), PathKey.From(newRoot), StringComparison.Ordinal);
        return new RelocationCheck(sourceId, newRoot, probe, match)
        {
            FolderIdMissing = otherPath && match == IdentityMatch.Verified && !StorageIdentities.ProvesSameFolder(source.Identity, probe.Identity),
        };
    }

    /// <summary>
    /// Points the source at <paramref name="newRoot"/>. Without <paramref name="confirmedByUser"/> only a verified identity is
    /// accepted. Catalogued paths are rewritten by the scan queued here (resumable; items, tags and collections are kept).
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder is not reachable, or its identity needs the user's confirmation.</exception>
    public async Task<RelocationCheck> RelocateAsync(Guid sourceId, string newRoot, bool confirmedByUser, CancellationToken cancellationToken = default)
    {
        var check = await CheckRelocationAsync(sourceId, newRoot, cancellationToken).ConfigureAwait(false);
        if (!check.Probe.IsReachable)
        {
            throw new InvalidOperationException("The new folder cannot be reached.");
        }

        if (check.NeedsConfirmation && !confirmedByUser)
        {
            throw new InvalidOperationException("The new folder could not be verified as the registered storage; the user must confirm.");
        }

        var source = (await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false))!;
        if (string.Equals(PathKey.From(source.RootPath), PathKey.From(newRoot), StringComparison.Ordinal))
        {
            // "This is my folder": the user confirms the storage now answering at the registered path (a restored copy, a
            // reformatted and refilled disk). Its identity is adopted and a scan reconciles the catalog with what is there.
            var accepted = new SourceCheck
            {
                State = SourceState.Available,
                Identity = check.Probe.Identity,
                Facts = check.Probe.Facts,
                Match = check.Match,
                Detail = "confirmed-by-user",
            };
            var change = await RecordAsync(source, accepted, cancellationToken).ConfigureAwait(false);
            await _store.SetLocationAvailabilityAsync(sourceId, SourceStateRules.RestorableOnReconnect(change.Previous), AvailabilityStatus.Available,
                cancellationToken).ConfigureAwait(false);
            await QueueScanAsync(source, JobPriority.User, cancellationToken).ConfigureAwait(false);
            return check;
        }

        await PointElsewhereAsync(source, check, reattachRemoved: false, cancellationToken).ConfigureAwait(false);
        return check;
    }

    /// <summary>Relocation to another path; with <paramref name="reattachRemoved"/> the removed folder comes back in the same transaction.</summary>
    private async Task<int> PointElsewhereAsync(Source source, RelocationCheck check, bool reattachRemoved, CancellationToken cancellationToken)
    {
        // A confirmed different storage replaces the recorded identity: from now on this storage is the source.
        var identity = check.Match is IdentityMatch.Verified or IdentityMatch.NotRecorded
            ? SourceStateRules.Merge(source.Identity, check.Probe.Identity)
            : check.Probe.Identity;
        var back = 0;
        if (reattachRemoved)
        {
            back = await _store.ReattachRemovedAsync(source.Id, check.NewRoot, identity, check.Probe.Facts.MountPoint, cancellationToken).ConfigureAwait(false);
            StateChanged?.Invoke(this, new SourceStateChangedEventArgs(source.Id, SourceState.Removed, SourceState.Unknown));
            source = (await _sources.GetAsync(source.Id, cancellationToken).ConfigureAwait(false))!;
        }
        else
        {
            await _store.BeginRelocationAsync(source.Id, check.NewRoot, identity, check.Probe.Facts.MountPoint,
                automatic: false, cancellationToken).ConfigureAwait(false);
        }

        var relocated = SourceStateRules.Evaluate(source with { RootPath = check.NewRoot, Identity = identity }, check.Probe);
        await RecordAsync(source, relocated, cancellationToken).ConfigureAwait(false);
        await QueueScanAsync(source, JobPriority.User, cancellationToken).ConfigureAwait(false);
        return back;
    }

    // ------------------------------------------------------------------ RA-01: the way back from Trash for removed folders

    /// <summary>
    /// Check #2 final re-audit (RA-01): restores items from ArchiveX Trash. Items whose every copy is in a removed folder bring that
    /// folder back with them — whatever happened to it: renamed, moved, on a disconnected drive or under another letter. The folder is
    /// listed again in the state its path is in now, its items keep their ids, tags and collections, and a folder that is not at its
    /// old place is then located (<see cref="RelocateAsync"/>, or <see cref="ReattachRemovedFolderAsync"/> directly from Trash).
    /// </summary>
    public async Task<TrashRestoreReport> RestoreFromTrashAsync(IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var catalog = _catalog ?? throw new InvalidOperationException("Restoring from Trash needs the library catalog.");
        var result = await catalog.RestoreFromTrashAsync(itemIds, cancellationToken).ConfigureAwait(false);
        var restored = result.Restored;
        var recycled = result.FilesInRecycleBin;
        var folders = new List<RestoredFolder>();
        var refused = new List<string>();
        var seen = new HashSet<Guid>();
        var pending = result.RemovedFolderIds.ToList();
        while (pending.Count > 0)
        {
            foreach (var id in pending.Where(seen.Add))
            {
                try
                {
                    var folder = await RestoreRemovedFolderAsync(id, cancellationToken).ConfigureAwait(false);
                    folders.Add(folder);
                    restored += folder.ItemsBack;
                }
                catch (CatalogConflictException ex)
                {
                    refused.Add(ex.Message);
                }
            }

            // An item with copies in two removed folders comes back once both are back: ask the catalog again for what is left.
            var again = await catalog.RestoreFromTrashAsync(itemIds, cancellationToken).ConfigureAwait(false);
            restored += again.Restored;
            recycled += again.FilesInRecycleBin;
            pending = again.RemovedFolderIds.Where(id => !seen.Contains(id)).ToList();
        }

        return new TrashRestoreReport(restored, recycled, folders) { Refused = refused, ExcludedItems = result.ExcludedItems };
    }

    /// <summary>
    /// RA-01: brings one removed folder back with the items its removal trashed, then checks it: Available folders are scanned, a drive
    /// under another letter is re-associated (verified identity only), and anything else is listed as missing or offline to be located.
    /// </summary>
    public async Task<RestoredFolder> RestoreRemovedFolderAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var source = await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
        if (!source.IsRemoved)
        {
            return new RestoredFolder(sourceId, source.RootPath, 0, source.State);
        }

        var back = await _store.ReviveRemovedAsync(sourceId, cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke(this, new SourceStateChangedEventArgs(sourceId, SourceState.Removed, SourceState.Unknown));
        var outcome = await CheckAsync(sourceId, queueScanOnReconnect: true, cancellationToken).ConfigureAwait(false);
        var current = (await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false))!;
        if (outcome is { Check.CanScan: true, ScanQueued: false })
        {
            await QueueScanAsync(current, JobPriority.User, cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Removed folder {Id} restored from Trash ({Count} item(s)); now {State}", sourceId, back, current.State);
        return new RestoredFolder(sourceId, current.RootPath, back, current.State) { RelocatedTo = outcome?.RelocatedTo };
    }

    /// <summary>
    /// RA-01: brings a removed folder back at <paramref name="newRoot"/> — the folder renamed or moved, copied to another drive, or a
    /// replaced drive. As for <see cref="RelocateAsync"/>, a folder whose identity is not verified needs <paramref name="confirmedByUser"/>;
    /// without it nothing changes. The items keep their ids, tags and collections; the scan queued here rewrites and reconciles paths.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder is not reachable, or its identity needs the user's confirmation.</exception>
    public async Task<TrashRestoreReport> ReattachRemovedFolderAsync(Guid sourceId, string newRoot, bool confirmedByUser, CancellationToken cancellationToken = default)
    {
        var check = await CheckRelocationAsync(sourceId, newRoot, cancellationToken).ConfigureAwait(false);
        if (!check.Probe.IsReachable)
        {
            throw new InvalidOperationException("The new folder cannot be reached.");
        }

        if (check.NeedsConfirmation && !confirmedByUser)
        {
            throw new InvalidOperationException("The new folder could not be verified as the removed folder; the user must confirm.");
        }

        var source = (await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false))!;
        int back;
        if (!source.IsRemoved || string.Equals(PathKey.From(source.RootPath), PathKey.From(newRoot), StringComparison.Ordinal))
        {
            // Its own path (or no longer removed): Restore checks overlaps before it changes anything, then the identity is confirmed.
            back = await _store.ReviveRemovedAsync(sourceId, cancellationToken).ConfigureAwait(false);
            if (back > 0 || source.IsRemoved)
            {
                StateChanged?.Invoke(this, new SourceStateChangedEventArgs(sourceId, SourceState.Removed, SourceState.Unknown));
            }

            await RelocateAsync(sourceId, newRoot, confirmedByUser, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // SR-03: a new place that ArchiveX refuses (its own data, the vault, another folder) changes nothing: the store validates
            // the new place before it brings the folder back, in the same transaction.
            back = await PointElsewhereAsync(source, check, reattachRemoved: true, cancellationToken).ConfigureAwait(false);
        }

        var current = (await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false))!;
        return new TrashRestoreReport(back, 0, [new RestoredFolder(sourceId, current.RootPath, back, current.State) { RelocatedTo = current.RootPath }]);
    }

    /// <summary>Counts what removing a folder that still has catalogued files would do.</summary>
    public Task<SourceRemovalPreview> PreviewRemovalAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
        _store.PreviewRemovalAsync(sourceId, cancellationToken);

    /// <summary>
    /// Removes a folder that still has catalogued files (ADR-111): the source is marked Removed at once (no checks or scans), and a
    /// job moves the items whose only copies were there to Trash (tags, collections and descriptions kept, restorable). Items with
    /// another copy keep it. Files on disk are never touched. Adding the same folder again brings the source back.
    /// </summary>
    public async Task<JobEnqueueResult> RemoveWithItemsAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var source = await _sources.GetAsync(sourceId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Source {sourceId} does not exist.");
        await _store.BeginRemovalAsync(sourceId, cancellationToken).ConfigureAwait(false);
        StateChanged?.Invoke(this, new SourceStateChangedEventArgs(sourceId, source.State, SourceState.Removed));
        return await _scheduler.EnqueueAsync(JobRequests.RemoveSource(sourceId, source.DisplayName), cancellationToken).ConfigureAwait(false);
    }

    private async Task<SourceStateChange> RecordAsync(Source source, SourceCheck check, CancellationToken cancellationToken)
    {
        var change = await _store.RecordCheckAsync(source.Id, check, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        if (change.Changed)
        {
            StateChanged?.Invoke(this, new SourceStateChangedEventArgs(source.Id, change.Previous, change.Current));
        }

        return change;
    }

    private async Task QueueScanAsync(Source source, JobPriority priority, CancellationToken cancellationToken)
    {
        try
        {
            await _scheduler.EnqueueAsync(JobRequests.Scan(source.Id, source.DisplayName, priority), cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // No scan handler registered (a partial composition): the next manual rescan reconciles.
            _logger.LogWarning(ex, "A scan of source {Id} could not be queued", source.Id);
        }
    }

    private sealed record Found(string Path, IdentityMatch Match, StorageProbe Probe);

    /// <summary>
    /// Looks for the source's volume among the local volumes mounted now (same serial, or the same volume GUID), at the same path
    /// below the volume root. Verified beats uncertain; nothing is changed here.
    /// </summary>
    private async Task<Found?> FindElsewhereAsync(Source source, CancellationToken cancellationToken)
    {
        var relative = SourceStateRules.RelativeToMount(source.RootPath, source.MountPoint);
        if (relative is null || source.Identity.VolumeSerial is not { } serial)
        {
            return null;
        }

        IReadOnlyList<MountedVolume> volumes;
        try
        {
            volumes = await _inspector.ListLocalVolumesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            _logger.LogInformation(ex, "Mounted volumes could not be listed");
            return null;
        }

        var currentKey = PathKey.From(source.RootPath);
        Found? uncertain = null;
        foreach (var volume in volumes)
        {
            var sameVolume = (volume.Serial is { } s && StorageIdentities.SameSerial(s, serial))
                || (volume.VolumeGuid is not null && string.Equals(volume.VolumeGuid, source.Identity.VolumeGuid, StringComparison.OrdinalIgnoreCase));
            if (!sameVolume)
            {
                continue;
            }

            var candidate = relative.Length == 0 ? volume.MountPoint : Path.Combine(volume.MountPoint, relative);
            if (string.Equals(PathKey.From(candidate), currentKey, StringComparison.Ordinal))
            {
                continue;
            }

            var probe = await _inspector.ProbeAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (!probe.IsReachable)
            {
                continue;
            }

            var match = StorageIdentities.Compare(source.Identity, probe.Identity);
            if (match == IdentityMatch.Verified)
            {
                return new Found(candidate, match, probe);
            }

            // A volume root has one fixed identity: a root that does not match is simply another place, never worth offering
            // (found in the real-app walk: a subst-drive source offered "C:\" after its mapping was removed).
            if (relative.Length > 0)
            {
                uncertain ??= new Found(candidate, match, probe);
            }
        }

        return uncertain;
    }
}
