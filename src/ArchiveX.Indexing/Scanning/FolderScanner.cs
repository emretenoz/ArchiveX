using System.Diagnostics;
using System.Globalization;
using System.Security;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Indexing.Scanning;

/// <summary>
/// Reconciliation scan of one registered folder.
/// <list type="bullet">
/// <item>Read-only: files are never opened; only directory metadata is read.</item>
/// <item>Bounded memory: known files are loaded one directory at a time and changes are written in batches.</item>
/// <item>Symbolic links and junctions are not followed (no traversal loops). Cloud placeholders are included.</item>
/// <item>An unreadable entry is recorded and skipped; files under an unreadable folder become Inaccessible, not Missing.</item>
/// <item>An unreachable root never marks anything deleted: it is Offline (volume absent) or Missing (folder absent).</item>
/// <item>Missing files are only determined after a complete, uncancelled walk.</item>
/// <item>Phase 15: the storage must be the registered one (identity check) before anything changes; if it disappears during the
/// walk (unplugged drive, dropped share) the scan stops before reconciliation and the files become Offline; the walk can be paused
/// and resumed from a checkpoint; on local NTFS, file IDs recognise renames and moves to any folder.</item>
/// </list>
/// </summary>
public sealed class FolderScanner : IFolderScanner
{
    public const int BatchSize = 500;
    public const int MaxRecordedErrors = 100;
    public const int MaxMoveCandidates = 20_000;

    private static readonly EnumerationOptions Enumeration = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private static readonly Dictionary<string, KnownLocation> NoneKnown = new(StringComparer.Ordinal);

    private readonly ISourceCatalog _catalog;
    private readonly ISourceStateStore _states;
    private readonly IStorageInspector _inspector;
    private readonly IClock _clock;
    private readonly ILogger<FolderScanner> _logger;

    private readonly ExclusionPlanFactory _plans;

    public FolderScanner(ISourceCatalog catalog, ISourceStateStore states, IStorageInspector inspector, IClock clock, ILogger<FolderScanner> logger,
        ExclusionPlanFactory plans)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _states = states ?? throw new ArgumentNullException(nameof(states));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _plans = plans ?? throw new ArgumentNullException(nameof(plans));
    }

    /// <summary>Test seam: called after each listed folder (simulate a drive disappearing mid-walk).</summary>
    internal Action<string>? AfterDirectory { get; set; }

    /// <summary>Test seam: forces the .NET enumerator (no file IDs), as on file systems without the directory ID class.</summary>
    internal bool DisableNativeListing { get; set; }

    public Task<ScanResult> ScanAsync(Guid sourceId, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
        RunAsync(sourceId, new ScanControl { Progress = progress }, cancellationToken);

    public async Task<ScanResult> RunAsync(Guid sourceId, ScanControl control, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(control);
        var session = await _catalog.BeginScanAsync(sourceId, control.ResumeFrom?.ScanNumber, cancellationToken).ConfigureAwait(false);
        var run = new Run(session, control);
        if (session.State == SourceState.Removed)
        {
            return run.Result(ScanOutcome.SourceRemoved);
        }

        _logger.LogInformation("Scan {Number} of source {Id} started{Resumed}", session.ScanNumber, sourceId, session.Resumed ? " (resumed)" : string.Empty);

        // Phase 15: the folder must be reachable and must be the registered storage before anything is changed.
        var probe = await _inspector.ProbeAsync(session.RootPath, cancellationToken).ConfigureAwait(false);
        var source = new Source { Id = sourceId, RootPath = session.RootPath, DisplayName = string.Empty, AddedUtc = default, Identity = session.Identity };
        var check = SourceStateRules.Evaluate(source, probe);
        if (!check.CanScan)
        {
            return await HandleUnavailableAsync(run, check, cancellationToken).ConfigureAwait(false);
        }

        await _states.RecordCheckAsync(sourceId, check, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        run.UseFileIds = probe.Facts.UsesFileIds && !DisableNativeListing;
        run.Serial = (check.Identity ?? session.Identity).VolumeSerial is { } serial ? unchecked((long)serial) : null;
        if (session.Resumed && control.ResumeFrom is { } resume)
        {
            run.Restore(resume);
        }

        var exclusions = new ExclusionMatcher(ExclusionMatcher.Defaults.Concat(session.Exclusions));
        try
        {
            if (session.RelocatingFrom is not null)
            {
                await RelocateAsync(run, cancellationToken).ConfigureAwait(false);
            }

            // ADR-165: folders the user, the system defaults or ArchiveX itself leaves out.
            await _catalog.RefreshExclusionsAsync(sourceId, cancellationToken).ConfigureAwait(false);
            run.Plan = await _plans.CreateAsync(session.RootPath, session.Settings, cancellationToken).ConfigureAwait(false);

            await WalkAsync(run, exclusions, cancellationToken).ConfigureAwait(false);
            await FlushAsync(run, cancellationToken).ConfigureAwait(false);

            // Phase 15: only a walk over the storage that is still there, and still the registered one, may decide what is missing.
            var after = await _inspector.ProbeAsync(session.RootPath, cancellationToken).ConfigureAwait(false);
            var afterCheck = SourceStateRules.Evaluate(source with { Identity = check.Identity ?? session.Identity }, after);
            if (!afterCheck.CanScan)
            {
                throw new StorageGoneException(afterCheck);
            }

            await ReconcileAsync(run, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageGoneException gone)
        {
            await DrainAsync(run).ConfigureAwait(false);
            _logger.LogWarning("Storage of source {Id} became unavailable during the scan ({State}); nothing was marked missing", sourceId, gone.Check.State);
            var result = await HandleUnavailableAsync(run, gone.Check, CancellationToken.None).ConfigureAwait(false);
            return result with { DisconnectedDuringScan = true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await DrainAsync(run).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await DrainAsync(run).ConfigureAwait(false);
            await _catalog.CompleteScanAsync(sourceId, AvailabilityStatus.Available, null, CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("Scan of source {Id} stopped after {Files} files", sourceId, run.FilesSeen);
            return run.Result(ScanOutcome.Cancelled);
        }

        // ADR-165: the exclusions changed while this scan ran: it walked with the old ones, so it is done again from the start.
        if (!await _catalog.IsScanCurrentAsync(sourceId, session.ScanNumber, cancellationToken).ConfigureAwait(false))
        {
            return await RunAsync(sourceId, control, cancellationToken).ConfigureAwait(false);
        }

        await _catalog.CompleteScanAsync(sourceId, AvailabilityStatus.Available, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var outcome = run.ErrorCount > 0 ? ScanOutcome.CompletedWithErrors : ScanOutcome.Completed;
        var final = run.Result(outcome);
        _logger.LogInformation(
            "Scan of source {Id} finished: {Outcome}, {Files} files, {Added} added, {Updated} updated, {Moved} moved ({ById} by file ID), {Missing} missing, {Errors} errors in {Duration}",
            sourceId, outcome, final.FilesSeen, final.Added, final.Updated, final.Moved, final.MovedByFileId, final.MarkedMissing, final.ErrorCount, final.Duration);
        return final;
    }

    /// <summary>
    /// The storage is not reachable or not the registered one: the source state and the files' availability are recorded
    /// (Offline / Inaccessible, or Missing only when the registered volume answers without the folder). Nothing is deleted.
    /// </summary>
    private async Task<ScanResult> HandleUnavailableAsync(Run run, SourceCheck check, CancellationToken cancellationToken)
    {
        var change = await _states.RecordCheckAsync(run.Session.SourceId, check, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var availability = check.LocationAvailability ?? AvailabilityStatus.Offline;
        await _catalog.CompleteScanAsync(run.Session.SourceId, availability, null, cancellationToken).ConfigureAwait(false);
        var outcome = check.State switch
        {
            SourceState.FolderMissing => ScanOutcome.SourceMissing,
            SourceState.AccessDenied => ScanOutcome.SourceInaccessible,
            SourceState.IdentityMismatch => ScanOutcome.IdentityMismatch,
            _ => ScanOutcome.SourceOffline,
        };
        if (outcome == ScanOutcome.SourceMissing)
        {
            run.MarkedMissing = change.LocationsChanged;
        }

        _logger.LogWarning("Source {Id} is not scannable ({State}); {Count} location(s) updated, nothing deleted", run.Session.SourceId, check.State, change.LocationsChanged);
        return run.Result(outcome);
    }

    /// <summary>Phase 15: rewrites catalogued paths from the source's old root to its new one, in short batches (resumable).</summary>
    private async Task RelocateAsync(Run run, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rewritten = await _states.RelocateBatchAsync(run.Session.SourceId, 2_000, cancellationToken).ConfigureAwait(false);
            if (rewritten == 0)
            {
                return;
            }

            run.Relocated += rewritten;
            run.Control.Progress?.Report(new ScanProgress(run.Relocated, 0, null));
        }
    }

    private async Task WalkAsync(Run run, ExclusionMatcher exclusions, CancellationToken cancellationToken)
    {
        var pending = run.Pending;
        if (pending.Count == 0 && !run.Restored)
        {
            pending.Push(run.Session.RootPath);
        }

        var sinceCheckpoint = Stopwatch.StartNew();
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();

            // A resumed scan may still hold a folder that was excluded after it was queued.
            if (run.Plan!.Ignores(directory))
            {
                continue;
            }
            var files = new List<DirectoryEntry>();
            var listing = ListDirectory(run, directory, exclusions, pending, files);
            if (listing is not null)
            {
                // Phase 15: an error that may mean "the drive went away" is confirmed with a bounded probe of the root.
                if (StorageErrors.MayBeDisconnect(listing) || listing is DirectoryNotFoundException)
                {
                    await ConfirmStillThereAsync(run, cancellationToken).ConfigureAwait(false);
                }

                run.MarkInaccessible(directory, listing.Message);
                continue;
            }

            AfterDirectory?.Invoke(directory);

            // First scan of a source: nothing can be known yet (sources never overlap, and every folder is visited once),
            // so the per-folder lookup is skipped (Phase 8: one database round trip per folder saved).
            var known = run.Session.HadLocations
                ? (await _catalog.GetKnownInDirectoryAsync(run.Session.SourceId, directory, cancellationToken).ConfigureAwait(false))
                    .ToDictionary(k => PathKey.From(k.Path), StringComparer.Ordinal)
                : NoneKnown;

            foreach (var entry in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(directory, entry.Name);
                var fileId = run.UseFileIds && entry.FileId != 0 ? entry.FileId.ToString("X16", CultureInfo.InvariantCulture) : null;
                var scanned = new ScannedFile(path, entry.Size, TruncateToMilliseconds(entry.LastWriteUtc)) { FileId = fileId };

                run.FilesSeen++;
                var key = PathKey.From(scanned.Path);
                if (known.Remove(key, out var existing))
                {
                    if (existing.SizeBytes != scanned.SizeBytes || existing.LastWriteUtc != scanned.LastWriteUtc)
                    {
                        run.Batch.Changed.Add(new LocationUpdate(existing.LocationId, scanned));
                        run.Updated++;
                    }
                    else
                    {
                        run.Batch.Seen.Add(existing.LocationId);
                        if (existing.Availability != AvailabilityStatus.Available)
                        {
                            run.Batch.StatusChanges.Add(new LocationStatus(existing.LocationId, AvailabilityStatus.Available));
                        }

                        if (fileId is not null && (!string.Equals(existing.FileId, fileId, StringComparison.Ordinal) || existing.VolumeSerial != run.Serial))
                        {
                            run.Batch.FileIds.Add(new LocationFileId(existing.LocationId, fileId));
                        }
                    }
                }
                else if (run.Session.ReservedPathKeys.Contains(key))
                {
                    // CHECK2-004: held by an interrupted file operation; Resume or Roll back records it in the original item.
                    _logger.LogInformation("Scan of source {Id} left a file uncatalogued: it belongs to an unfinished file operation", run.Session.SourceId);
                }
                else if (run.Session.HadLocations && run.MoveCandidates.Count < MaxMoveCandidates)
                {
                    // Held back until the end of the scan: it may be a known file that was renamed or moved.
                    run.MoveCandidates.Add(scanned);
                }
                else
                {
                    run.Batch.NewFiles.Add(scanned);
                }

                if (run.Batch.Count >= BatchSize)
                {
                    await FlushBehindAsync(run, cancellationToken).ConfigureAwait(false);
                }
            }

            run.Report(directory);
            if (run.Control.SaveCheckpoint is { } save && sinceCheckpoint.Elapsed >= run.Control.CheckpointInterval)
            {
                await FlushAsync(run, cancellationToken).ConfigureAwait(false);
                if (run.Checkpoint() is { } checkpoint)
                {
                    await save(checkpoint).ConfigureAwait(false);
                }

                sinceCheckpoint.Restart();
            }
        }
    }

    /// <summary>Probes the root; throws <see cref="StorageGoneException"/> when the storage is no longer the reachable, registered one.</summary>
    private async Task ConfirmStillThereAsync(Run run, CancellationToken cancellationToken)
    {
        var probe = await _inspector.ProbeAsync(run.Session.RootPath, cancellationToken).ConfigureAwait(false);
        var source = new Source { Id = run.Session.SourceId, RootPath = run.Session.RootPath, DisplayName = string.Empty, AddedUtc = default, Identity = run.Session.Identity };
        var check = SourceStateRules.Evaluate(source, probe);
        if (!check.CanScan)
        {
            throw new StorageGoneException(check);
        }
    }

    /// <summary>Lists one directory. Returns the error when it could not be read at all (null on success).</summary>
    private Exception? ListDirectory(Run run, string directory, ExclusionMatcher exclusions, Stack<string> pending, List<DirectoryEntry> files)
    {
        var entries = new List<DirectoryEntry>();
        try
        {
            if (DisableNativeListing || !DirectoryLister.TryList(directory, entries))
            {
                entries.Clear();
                ListManaged(run, directory, entries);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            if (entries.Count == 0)
            {
                return ex;
            }

            // Partially listed: what we have is used, the rest of the folder counts as inaccessible.
            run.MarkInaccessible(directory, ex.Message);
        }

        foreach (var entry in entries)
        {
            if (exclusions.IsExcluded(entry.Name))
            {
                run.Excluded++;
                continue;
            }

            if (entry.IsReparsePoint && IsLink(Path.Combine(directory, entry.Name), entry.IsDirectory))
            {
                run.SkippedLinks++;
                continue;
            }

            if (entry.IsDirectory)
            {
                var child = Path.Combine(directory, entry.Name);
                var childId = run.UseFileIds && entry.FileId != 0 ? entry.FileId.ToString("X16", CultureInfo.InvariantCulture) : null;
                if (run.Plan!.Check(child, childId).Verdict != ExclusionVerdict.None)
                {
                    run.Excluded++;
                    continue;
                }

                pending.Push(child);
            }
            else
            {
                files.Add(entry);
            }
        }

        return null;
    }

    /// <summary>Fallback listing through the .NET enumerator (no file IDs). Per-file errors are recorded and the file skipped.</summary>
    private static void ListManaged(Run run, string directory, List<DirectoryEntry> entries)
    {
        using var enumerator = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Enumeration).GetEnumerator();
        while (enumerator.MoveNext())
        {
            var info = enumerator.Current;
            try
            {
                entries.Add(info is FileInfo file
                    ? new DirectoryEntry(file.Name, file.Attributes, file.Length, file.LastWriteTimeUtc, 0)
                    : new DirectoryEntry(info.Name, info.Attributes, 0, default, 0));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                run.RecordError(info.FullName, ex.Message);
            }
        }
    }

    /// <summary>Symbolic links and junctions. Cloud-file placeholders are reparse points too but are not links.</summary>
    private static bool IsLink(string path, bool isDirectory)
    {
        try
        {
            FileSystemInfo entry = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
            return entry.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // cannot tell: do not follow
        }
    }

    private async Task ReconcileAsync(Run run, CancellationToken cancellationToken)
    {
        var missing = new List<KnownLocation>();
        Guid? after = null;
        while (true)
        {
            var page = await _catalog.GetUnseenAsync(run.Session, after, 1000, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            after = page[^1].LocationId;
            foreach (var location in page)
            {
                if (location.Availability == AvailabilityStatus.Deleted)
                {
                    continue;
                }

                if (run.IsUnderInaccessibleDirectory(location.Path))
                {
                    run.MarkedInaccessible++;
                    if (location.Availability != AvailabilityStatus.Inaccessible)
                    {
                        run.Batch.StatusChanges.Add(new LocationStatus(location.LocationId, AvailabilityStatus.Inaccessible));
                    }
                }
                else if (run.MoveCandidates.Count > 0 && missing.Count < MaxMoveCandidates)
                {
                    missing.Add(location);
                }
                else
                {
                    MarkMissing(run, location);
                }

                if (run.Batch.Count >= BatchSize)
                {
                    await FlushAsync(run, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        var moves = MatchMoves(run.MoveCandidates, missing, run.Serial, out var byFileId);
        run.MovedByFileId = byFileId;
        foreach (var file in run.MoveCandidates)
        {
            if (moves.TryGetValue(file, out var original))
            {
                run.Batch.Moved.Add(new LocationUpdate(original.LocationId, file));
                run.Moved++;
            }
            else
            {
                run.Batch.NewFiles.Add(file);
            }

            if (run.Batch.Count >= BatchSize)
            {
                await FlushAsync(run, cancellationToken).ConfigureAwait(false);
            }
        }

        var movedIds = moves.Values.Select(m => m.LocationId).ToHashSet();
        foreach (var location in missing.Where(m => !movedIds.Contains(m.LocationId)))
        {
            MarkMissing(run, location);
            if (run.Batch.Count >= BatchSize)
            {
                await FlushAsync(run, cancellationToken).ConfigureAwait(false);
            }
        }

        await FlushAsync(run, cancellationToken).ConfigureAwait(false);
    }

    private static void MarkMissing(Run run, KnownLocation location)
    {
        run.MarkedMissing++;
        if (location.Availability != AvailabilityStatus.Missing)
        {
            run.Batch.StatusChanges.Add(new LocationStatus(location.LocationId, AvailabilityStatus.Missing));
        }
    }

    internal static Dictionary<ScannedFile, KnownLocation> MatchMoves(IReadOnlyList<ScannedFile> newFiles, IReadOnlyList<KnownLocation> missing) =>
        MatchMoves(newFiles, missing, null, out _);

    /// <summary>
    /// A new file is treated as a moved/renamed known file when (Phase 15) it has the same file ID on the same volume and the same
    /// size and modification time — wherever it moved and whatever it is called now; otherwise only when size and modification time
    /// match, it keeps either its name or its folder, and the pairing is unambiguous in both directions.
    /// </summary>
    internal static Dictionary<ScannedFile, KnownLocation> MatchMoves(IReadOnlyList<ScannedFile> newFiles, IReadOnlyList<KnownLocation> missing,
        long? volumeSerial, out long byFileId)
    {
        byFileId = 0;
        var result = new Dictionary<ScannedFile, KnownLocation>();
        if (newFiles.Count == 0 || missing.Count == 0)
        {
            return result;
        }

        var matched = new HashSet<Guid>();
        if (volumeSerial is not null)
        {
            var byId = missing
                .Where(m => m.FileId is not null && m.VolumeSerial == volumeSerial)
                .GroupBy(m => m.FileId!, StringComparer.Ordinal)
                .Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var claimants = newFiles.Where(f => f.FileId is not null).GroupBy(f => f.FileId!, StringComparer.Ordinal).Where(g => g.Count() == 1);
            foreach (var group in claimants)
            {
                var file = group.First();
                if (byId.TryGetValue(group.Key, out var location) && location.SizeBytes == file.SizeBytes && location.LastWriteUtc == file.LastWriteUtc)
                {
                    result[file] = location;
                    matched.Add(location.LocationId);
                    byFileId++;
                }
            }
        }

        var bySignature = missing
            .Where(m => m.LastWriteUtc is not null && !matched.Contains(m.LocationId))
            .GroupBy(m => (m.SizeBytes, m.LastWriteUtc!.Value))
            .ToDictionary(g => g.Key, g => g.ToList());

        var proposals = new Dictionary<ScannedFile, KnownLocation>();
        var claims = new Dictionary<Guid, int>();
        foreach (var file in newFiles)
        {
            if (result.ContainsKey(file) || !bySignature.TryGetValue((file.SizeBytes, file.LastWriteUtc), out var candidates))
            {
                continue;
            }

            var matches = candidates.Where(m => SameName(m.Path, file.Path) || SameDirectory(m.Path, file.Path)).Take(2).ToList();
            if (matches.Count == 1)
            {
                proposals[file] = matches[0];
                claims[matches[0].LocationId] = claims.GetValueOrDefault(matches[0].LocationId) + 1;
            }
        }

        foreach (var (file, location) in proposals)
        {
            if (claims[location.LocationId] == 1)
            {
                result[file] = location;
            }
        }

        return result;
    }

    private static bool SameName(string a, string b) =>
        string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);

    private static bool SameDirectory(string a, string b) =>
        string.Equals(PathKey.From(Path.GetDirectoryName(a)!), PathKey.From(Path.GetDirectoryName(b)!), StringComparison.Ordinal);

    /// <summary>Writes the current batch and waits for it (and for a batch still in flight).</summary>
    private async Task FlushAsync(Run run, CancellationToken cancellationToken)
    {
        await AwaitPendingAsync(run).ConfigureAwait(false);
        if (run.Batch.Count == 0)
        {
            return;
        }

        var batch = run.Batch.Build();
        run.Batch = new BatchBuilder();
        Record(run, await _catalog.ApplyScanBatchAsync(run.Session, batch, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Walk phase (Phase 8): hands the batch to the database and keeps listing folders while it commits. At most one batch
    /// is in flight (the next flush waits for it), so memory stays bounded at two batches and SQLite still sees one writer.
    /// The walk never reads what a pending batch writes: each folder is visited once and its known files are loaded before
    /// its own changes are queued; reconciliation starts only after <see cref="FlushAsync"/> has drained everything.
    /// </summary>
    private async Task FlushBehindAsync(Run run, CancellationToken cancellationToken)
    {
        await AwaitPendingAsync(run).ConfigureAwait(false);
        var batch = run.Batch.Build();
        run.Batch = new BatchBuilder();
        run.InFlight = _catalog.ApplyScanBatchAsync(run.Session, batch, cancellationToken);
    }

    private static async Task AwaitPendingAsync(Run run)
    {
        if (run.InFlight is { } pending)
        {
            run.InFlight = null;
            Record(run, await pending.ConfigureAwait(false));
        }
    }

    /// <summary>After a failure or cancellation: lets an in-flight batch finish (or fail) before the scan returns.</summary>
    private async Task DrainAsync(Run run)
    {
        if (run.InFlight is not { } pending)
        {
            return;
        }

        run.InFlight = null;
        try
        {
            Record(run, await pending.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.Data.Common.DbException)
        {
            _logger.LogInformation(ex, "A pending scan batch of source {Id} did not complete", run.Session.SourceId);
        }
    }

    private static void Record(Run run, ScanBatchResult result)
    {
        run.Added += result.Added;
        if (result.Skipped > 0)
        {
            run.RecordError(run.Session.RootPath, $"{result.Skipped} file(s) skipped because they are already catalogued.");
        }
    }

    private static DateTimeOffset TruncateToMilliseconds(DateTime utc) =>
        DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds());

    /// <summary>The storage became unavailable (or another storage answers) while the scan ran.</summary>
    private sealed class StorageGoneException(SourceCheck check) : Exception("The storage became unavailable during the scan.")
    {
        public SourceCheck Check { get; } = check;
    }

    private sealed class BatchBuilder
    {
        public List<ScannedFile> NewFiles { get; } = [];

        public List<LocationUpdate> Changed { get; } = [];

        public List<LocationUpdate> Moved { get; } = [];

        public List<Guid> Seen { get; } = [];

        public List<LocationStatus> StatusChanges { get; } = [];

        public List<LocationFileId> FileIds { get; } = [];

        public int Count => NewFiles.Count + Changed.Count + Moved.Count + Seen.Count + StatusChanges.Count + FileIds.Count;

        public ScanBatch Build() => new()
        {
            NewFiles = NewFiles,
            Changed = Changed,
            Moved = Moved,
            Seen = Seen,
            StatusChanges = StatusChanges,
            FileIds = FileIds,
        };
    }

    private sealed class Run(ScanSession session, ScanControl control)
    {
        public ExclusionPlan? Plan { get; set; }

        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly List<ScanError> _errors = [];
        private readonly HashSet<string> _inaccessible = new(StringComparer.Ordinal);
        private long _lastReportTicks = long.MinValue / 2; // first report is sent immediately

        public ScanSession Session { get; } = session;

        public ScanControl Control { get; } = control;

        public BatchBuilder Batch { get; set; } = new();

        public List<ScannedFile> MoveCandidates { get; } = [];

        public Stack<string> Pending { get; } = new();

        public bool Restored { get; private set; }

        public bool UseFileIds { get; set; }

        public long? Serial { get; set; }

        public long FilesSeen { get; set; }

        public long Added { get; set; }

        public long Updated { get; set; }

        public long Moved { get; set; }

        public long MovedByFileId { get; set; }

        public long Relocated { get; set; }

        public long MarkedMissing { get; set; }

        public long MarkedInaccessible { get; set; }

        public long Excluded { get; set; }

        public long SkippedLinks { get; set; }

        public long ErrorCount { get; private set; }

        /// <summary>The batch being committed while the walk continues (at most one).</summary>
        public Task<ScanBatchResult>? InFlight { get; set; }

        public void RecordError(string path, string message)
        {
            ErrorCount++;
            if (_errors.Count < MaxRecordedErrors)
            {
                _errors.Add(new ScanError(path, message));
            }
        }

        public void MarkInaccessible(string directory, string message)
        {
            RecordError(directory, message);
            _inaccessible.Add(TrimSeparator(PathKey.From(directory)));
        }

        /// <summary>Continues a paused or interrupted walk (same scan number: what it committed counts as seen).</summary>
        public void Restore(ScanCheckpoint checkpoint)
        {
            Restored = true;
            foreach (var directory in checkpoint.Pending)
            {
                Pending.Push(directory);
            }

            MoveCandidates.AddRange(checkpoint.MoveCandidates);
            foreach (var key in checkpoint.Inaccessible)
            {
                _inaccessible.Add(key);
            }

            FilesSeen = checkpoint.FilesSeen;
            Added = checkpoint.Added;
            Updated = checkpoint.Updated;
            Excluded = checkpoint.Excluded;
            SkippedLinks = checkpoint.SkippedLinks;
            ErrorCount = checkpoint.ErrorCount;
            _errors.AddRange(checkpoint.Errors.Take(MaxRecordedErrors));
        }

        /// <summary>The walk state, or null when it is too large to save (the previous checkpoint stays valid).</summary>
        public ScanCheckpoint? Checkpoint()
        {
            if (Pending.Count > ScanCheckpoint.MaxPending || MoveCandidates.Count > ScanCheckpoint.MaxMoveCandidates)
            {
                return null;
            }

            return new ScanCheckpoint
            {
                ScanNumber = Session.ScanNumber,
                Pending = Pending.Reverse().ToArray(),
                MoveCandidates = MoveCandidates.ToArray(),
                Inaccessible = _inaccessible.ToArray(),
                FilesSeen = FilesSeen,
                Added = Added,
                Updated = Updated,
                Excluded = Excluded,
                SkippedLinks = SkippedLinks,
                ErrorCount = ErrorCount,
                Errors = _errors.Take(20).ToArray(),
            };
        }

        /// <summary>
        /// True when a parent folder of <paramref name="path"/> could not be read. Walks the parent chain against a set
        /// (O(depth) per location) instead of comparing with every unreadable folder (O(folders), Phase 8).
        /// </summary>
        public bool IsUnderInaccessibleDirectory(string path)
        {
            if (_inaccessible.Count == 0)
            {
                return false;
            }

            var lookup = _inaccessible.GetAlternateLookup<ReadOnlySpan<char>>();
            var key = PathKey.From(path).AsSpan();
            for (var cut = key.LastIndexOf('\\'); cut > 0; cut = key[..cut].LastIndexOf('\\'))
            {
                if (lookup.Contains(key[..cut]))
                {
                    return true;
                }
            }

            return false;
        }

        public void Report(string directory)
        {
            if (Control.Progress is not { } progress)
            {
                return;
            }

            var now = _stopwatch.ElapsedMilliseconds;
            if (now - _lastReportTicks < 150)
            {
                return;
            }

            _lastReportTicks = now;
            progress.Report(new ScanProgress(FilesSeen, Added, directory));
        }

        public ScanResult Result(ScanOutcome outcome)
        {
            Control.Progress?.Report(new ScanProgress(FilesSeen, Added, null));
            return new ScanResult(Session.SourceId, outcome, FilesSeen, Added, Updated, Moved, MarkedMissing, MarkedInaccessible,
                Excluded, SkippedLinks, _errors.ToArray(), ErrorCount, _stopwatch.Elapsed)
            {
                Relocated = Relocated,
                Resumed = Session.Resumed,
                MovedByFileId = MovedByFileId,
            };
        }

        private static string TrimSeparator(string key) => key.Length > 1 && key.EndsWith('\\') ? key[..^1] : key;
    }
}
