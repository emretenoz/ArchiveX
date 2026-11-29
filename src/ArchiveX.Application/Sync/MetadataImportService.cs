using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Security;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Sync;

/// <summary>A folder of the other device as the review shows it, with the local folder it is mapped to (if any).</summary>
public sealed record ForeignSourceRow(PortableSource Source, long Items, Guid? MappedTo);

/// <summary>Everything the review page shows about one import.</summary>
public sealed record ImportReview(
    ImportRecord Import,
    PortableManifest Manifest,
    bool IsNewerMinorVersion,
    ImportOptions Options,
    ImportCounters Counters,
    IReadOnlyDictionary<ConflictKind, (long Total, long Unresolved)> ConflictCounts,
    IReadOnlyList<ForeignSourceRow> Sources,
    IReadOnlyList<LocalSourceInfo> LocalSources,
    long ItemsWithoutLocation)
{
    public long UnresolvedConflicts => ConflictCounts.Values.Sum(c => c.Unresolved);

    /// <summary>CHECK2-007: number of reviewed changes (made without a conflict) per field.</summary>
    public IReadOnlyDictionary<ConflictField, long> ChangeCounts { get; init; } = new Dictionary<ConflictField, long>();

    public long TotalChanges => ChangeCounts.Values.Sum();

    /// <summary>RA-03: how many of the listed changes the review page has shown (a reviewed apply makes only those).</summary>
    public long ShownChanges { get; init; }

    /// <summary>
    /// SR-04: the package was received over an authenticated LAN session from the device it names; agreements with that device apply.
    /// False for a package opened from a file: every difference is a conflict.
    /// </summary>
    public bool PeerAuthenticated { get; init; }

    /// <summary>CHECK2-007: the analysis this review shows; <see cref="MetadataImportService.ApplyReviewedAsync"/> applies only this one.</summary>
    public long Revision => Import.ReviewRevision;

    public bool CanApply => Import.State is ImportState.Review or ImportState.Interrupted && UnresolvedConflicts == 0;
}

/// <summary>
/// Imports a portable package (ADR-121, ADR-123): validate completely → keep a private verified copy → analyse (nothing in the catalog
/// changes) → the user reviews changes, maps folders and resolves every conflict → apply in batches, each in one transaction together
/// with the resume cursor → summary. Applying re-derives every decision from the current catalog with the same planner, so the result
/// is deterministic and a record edited after the review is left alone and reported. Foreign paths are never scanned, registered or
/// opened: a folder mapping only looks up paths already in this catalog.
/// </summary>
public sealed class MetadataImportService
{
    public const int BatchSize = 500;

    private static readonly JsonSerializerOptions JsonOptions = new();

    private readonly ISyncCatalog _catalog;
    private readonly IDeviceIdentityStore _identity;
    private readonly IAppPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<MetadataImportService> _logger;

    public MetadataImportService(ISyncCatalog catalog, IDeviceIdentityStore identity, IAppPaths paths, IClock clock, ILogger<MetadataImportService> logger)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Test seam: called after each committed apply batch with the cursor (fault injection, like a killed process).</summary>
    internal Action<long>? AfterBatchHook { get; set; }

    private string ImportsFolder => Path.Combine(_paths.Root, "sync", "imports");

    /// <summary>
    /// Validates the package, keeps a private copy, records the import and analyses it with the default options. SR-04: a package
    /// opened from a file is unauthenticated whatever device id its manifest names: it uses and moves no agreement with that device,
    /// and every field whose local value differs from the incoming one is a conflict the user decides.
    /// </summary>
    /// <exception cref="PortablePackageException">The package is refused; nothing was changed.</exception>
    public Task<ImportReview> OpenAsync(string packagePath, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default) =>
        OpenCoreAsync(packagePath, null, progress, cancellationToken);

    /// <summary>
    /// SR-04: opens a package received over an authenticated LAN session. <paramref name="authenticatedPeer"/> is the paired device the
    /// session authenticated (supplied by the receive path, never read from the package); the package must name that device as its
    /// writer. Only such a package uses the agreements with that device (ADR-163) and moves them when applied.
    /// </summary>
    /// <exception cref="PortablePackageException">The package is refused (also when another device wrote it); nothing was changed.</exception>
    public Task<ImportReview> OpenReceivedAsync(string packagePath, Guid authenticatedPeer, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (authenticatedPeer == Guid.Empty)
        {
            throw new ArgumentException("The authenticated sender is required.", nameof(authenticatedPeer));
        }

        return OpenCoreAsync(packagePath, authenticatedPeer, progress, cancellationToken);
    }

    private async Task<ImportReview> OpenCoreAsync(string packagePath, Guid? authenticatedPeer, IProgress<SyncProgress>? progress, CancellationToken cancellationToken)
    {
        var source = PathPolicy.Require(packagePath, "package file");
        var identity = RequireIdentity();
        var importId = Guid.CreateVersion7();
        var copyName = importId.ToString("N") + PortableFormat.FileExtension;
        string copyPath;
        string sha;
        using (var folder = OwnedDirectory.Open(_paths.Root, Path.Combine("sync", "imports")))
        {
            copyPath = folder.PathOf(copyName);
            progress?.Report(new SyncProgress(SyncPhase.Copying, 0, null));
            try
            {
                await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.SequentialScan);
                if (SafeFileSystem.Inspect(source).IsReparsePoint)
                {
                    throw new PortablePackageException(PackageProblem.NotAPackage, "The selected file is a link, not a package file. It is not read.");
                }

                await using var output = folder.CreateNew(copyName, FileAccess.Write, FileOptions.None, 128 * 1024);
                await input.CopyToAsync(output, cancellationToken);
                output.Flush(flushToDisk: true);
            }
            catch
            {
                folder.DeleteFile(copyName);
                throw;
            }
        }

        try
        {
            await using (var stream = new FileStream(copyPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024))
            {
                sha = await SyncHash.Sha256Async(stream, cancellationToken);
            }

            var (manifest, summary) = await Task.Run(() =>
            {
                using var reader = PortablePackageReader.Open(copyPath);
                return (reader.Manifest, PortablePackageValidator.Validate(reader, cancellationToken));
            }, cancellationToken);
            if (manifest.OriginDeviceId == identity.DeviceId || identity.PreviousIds.Contains(manifest.OriginDeviceId))
            {
                throw new PortablePackageException(PackageProblem.OwnPackage,
                    "This package was written by a device with this installation's own identity. Either it is this device's own export, or the data folder was copied to another computer: then renew the identity on one of them first.");
            }

            if (authenticatedPeer is { } peer && manifest.OriginDeviceId != peer)
            {
                throw new PortablePackageException(PackageProblem.IntegrityMismatch, "The package was not written by the device that sent it.");
            }

            var options = new ImportOptions { SourceMap = await RememberedMappingsAsync(manifest.OriginDeviceId, summary.Sources, cancellationToken) };
            await _catalog.CreateImportAsync(new ImportRecord
            {
                Id = importId, PackageId = manifest.PackageId, PackagePath = copyPath, PackageSha256 = sha, Origin = manifest.OriginDeviceId,
                OriginLabel = manifest.OriginLabel, Sequence = manifest.Sequence, State = ImportState.Review,
                OptionsJson = SerializeOptions(options, authenticatedPeer), CreatedUtc = _clock.UtcNow,
            }, cancellationToken);
            _logger.LogInformation("Opened metadata package {PackageId} from device {Origin} (sequence {Sequence}, {Items} items) as import {ImportId}",
                manifest.PackageId, manifest.OriginDeviceId, manifest.Sequence, manifest.Counts.Items, importId);
            await RunAsync(importId, PlanMode.Analyze, progress, cancellationToken);
            return await GetReviewAsync(importId, cancellationToken);
        }
        catch
        {
            TryDelete(copyPath);
            throw;
        }
    }

    private async Task<Dictionary<Guid, Guid>> RememberedMappingsAsync(Guid origin, IReadOnlyList<PortableSource> sources, CancellationToken ct)
    {
        var defs = await _catalog.ReadDefinitionsAsync(origin, ct);
        var locals = await _catalog.ListLocalSourcesAsync(ct);
        var map = new Dictionary<Guid, Guid>();
        foreach (var s in sources)
        {
            if (defs.SourceMap.TryGetValue(s.Id, out var local) && locals.Any(l => l.Id == local))
            {
                map[s.Id] = local;
            }
        }

        return map;
    }

    /// <summary>Changes the options (folder mappings, unmatched items, deletions) and analyses the package again.</summary>
    public async Task<ImportReview> UpdateOptionsAsync(Guid importId, ImportOptions options, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var import = await RequireImportAsync(importId, cancellationToken);
        if (import.State != ImportState.Review)
        {
            throw new InvalidOperationException("Only an import that has not been applied can be changed.");
        }

        var locals = (await _catalog.ListLocalSourcesAsync(cancellationToken)).Select(l => l.Id).ToHashSet();
        foreach (var (foreign, local) in options.SourceMap)
        {
            if (!locals.Contains(local))
            {
                throw new ArgumentException("A folder can only be mapped to a folder registered in this library.", nameof(options));
            }

            await _catalog.SetSourceMapAsync(import.Origin, foreign, local, cancellationToken);
        }

        foreach (var foreign in ForeignSources(ParseOptions(import.OptionsJson)).Except(options.SourceMap.Keys))
        {
            await _catalog.SetSourceMapAsync(import.Origin, foreign, null, cancellationToken);
        }

        // SR-04: how the package arrived is kept from the import record, never taken from the caller's options.
        await _catalog.UpdateImportOptionsAsync(importId, SerializeOptions(options, ReceivedFrom(import)), cancellationToken);
        await RunAsync(importId, PlanMode.Analyze, progress, cancellationToken);
        return await GetReviewAsync(importId, cancellationToken);
    }

    private static IEnumerable<Guid> ForeignSources(ImportOptions options) => options.SourceMap.Keys;

    public async Task<ImportReview> GetReviewAsync(Guid importId, CancellationToken cancellationToken = default)
    {
        var import = await RequireImportAsync(importId, cancellationToken);
        var options = ParseOptions(import.OptionsJson);
        var (manifest, newer, summary) = await Task.Run(() =>
        {
            using var reader = PortablePackageReader.Open(import.PackagePath);
            return (reader.Manifest, reader.IsNewerMinorVersion, ReadSources(reader, cancellationToken));
        }, cancellationToken);
        var rows = summary.Sources.Select(s => new ForeignSourceRow(s, summary.ItemsPerSource.GetValueOrDefault(s.Id), options.SourceMap.TryGetValue(s.Id, out var m) ? m : null)).ToList();
        return new ImportReview(import, manifest, newer, options, ImportCounters.FromJson(import.SummaryJson),
            await _catalog.CountConflictsAsync(importId, cancellationToken), rows, await _catalog.ListLocalSourcesAsync(cancellationToken), summary.ItemsWithoutLocation)
        {
            ChangeCounts = await _catalog.CountChangesAsync(importId, cancellationToken),
            ShownChanges = await _catalog.CountShownChangesAsync(importId, cancellationToken),
            PeerAuthenticated = IsPeerAuthenticated(import),
        };
    }

    /// <summary>
    /// CHECK2-007: a page of the changes this import would make without a conflict — record, field, current value and incoming value —
    /// optionally of one field. Applying makes only these changes (and the resolved conflicts).
    /// </summary>
    public Task<IReadOnlyList<SyncChange>> GetChangesAsync(Guid importId, ConflictField? field, long afterSeq, int limit, CancellationToken cancellationToken = default) =>
        _catalog.ReadChangesAsync(importId, field, afterSeq, Math.Clamp(limit, 1, 200), cancellationToken);

    /// <summary>
    /// RA-03: the review page has put these changes (by sequence number) on screen. A reviewed apply makes only changes marked so; the
    /// marks belong to <paramref name="reviewedRevision"/> and are refused for any other analysis.
    /// </summary>
    /// <exception cref="StaleReviewException">The import was analysed again after the shown review; nothing was marked.</exception>
    public async Task MarkChangesShownAsync(Guid importId, long reviewedRevision, IReadOnlyCollection<long> seqs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(seqs);
        var import = await RequireImportAsync(importId, cancellationToken);
        if (import.ReviewRevision != reviewedRevision)
        {
            throw new StaleReviewException();
        }

        if (seqs.Count > 0)
        {
            await _catalog.MarkChangesShownAsync(importId, seqs, cancellationToken);
        }
    }

    /// <summary>Folders and per-folder counts (a full read; the package is the private, verified copy).</summary>
    private static PackageSummary ReadSources(PortablePackageReader reader, CancellationToken ct) => PortablePackageValidator.Validate(reader, ct);

    public Task<IReadOnlyList<SyncConflict>> GetConflictsAsync(Guid importId, ConflictKind? kind, long afterSeq, int limit, CancellationToken cancellationToken = default) =>
        _catalog.ReadConflictsAsync(importId, kind, afterSeq, Math.Clamp(limit, 1, 200), cancellationToken);

    /// <summary>Sets a resolution for some conflicts (by sequence number), one kind, or all; returns how many changed.</summary>
    public async Task<long> ResolveAsync(Guid importId, ConflictResolution resolution, ConflictKind? kind = null, IReadOnlyCollection<long>? seqs = null, bool onlyUnresolved = false, CancellationToken cancellationToken = default)
    {
        var import = await RequireImportAsync(importId, cancellationToken);
        if (import.State is not (ImportState.Review or ImportState.Interrupted))
        {
            throw new InvalidOperationException("The conflicts of an applied or discarded import cannot be changed.");
        }

        return await _catalog.SetResolutionAsync(importId, resolution, kind, seqs, onlyUnresolved, cancellationToken);
    }

    /// <summary>
    /// CHECK2-007: applies the import only if <paramref name="reviewedRevision"/> is still its current analysis — a review screen that
    /// shows an older analysis (the options were changed and the package analysed again elsewhere) cannot apply the newer one. RA-03:
    /// only the listed changes the page has shown (<see cref="MarkChangesShownAsync"/>) are made; the others are left alone, their
    /// bases do not move, and they are counted (<see cref="ImportCounters.NotShown"/>).
    /// </summary>
    /// <exception cref="StaleReviewException">The import was analysed again after the shown review; nothing was applied.</exception>
    public async Task<ImportCounters> ApplyReviewedAsync(Guid importId, long reviewedRevision, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var import = await RequireImportAsync(importId, cancellationToken);
        if (import.ReviewRevision != reviewedRevision)
        {
            throw new StaleReviewException();
        }

        return await ApplyCoreAsync(importId, requireShown: true, progress, cancellationToken);
    }

    /// <summary>
    /// Applies an import with every listed change, shown or not (tests and benchmarks that check the listed changes themselves). Every
    /// conflict must have a resolution. Only the changes the review listed are made (CHECK2-007); a record whose value changed since the
    /// analysis is left alone and counted as changed since the review. RA-03: internal — the page applies with
    /// <see cref="ApplyReviewedAsync"/>, which makes only the changes it has shown.
    /// </summary>
    internal Task<ImportCounters> ApplyAsync(Guid importId, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default) =>
        ApplyCoreAsync(importId, requireShown: false, progress, cancellationToken);

    private async Task<ImportCounters> ApplyCoreAsync(Guid importId, bool requireShown, IProgress<SyncProgress>? progress, CancellationToken cancellationToken)
    {
        RequireIdentity();
        var import = await RequireImportAsync(importId, cancellationToken);
        if (import.State is not (ImportState.Review or ImportState.Interrupted))
        {
            throw new InvalidOperationException("This import has already been applied or discarded.");
        }

        var counts = await _catalog.CountConflictsAsync(importId, cancellationToken);
        if (counts.Values.Sum(c => c.Unresolved) > 0)
        {
            throw new InvalidOperationException("Every conflict needs a decision before the import can be applied.");
        }

        await using (var stream = new FileStream(import.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024))
        {
            if (!string.Equals(await SyncHash.Sha256Async(stream, cancellationToken), import.PackageSha256, StringComparison.Ordinal))
            {
                await _catalog.UpdateImportAsync(importId, ImportState.Failed, null, null, null, null, "The reviewed package copy changed on disk; nothing was applied.", cancellationToken);
                throw new PortablePackageException(PackageProblem.IntegrityMismatch, "The reviewed package copy changed on disk; nothing was applied.");
            }
        }

        await _catalog.UpdateImportAsync(importId, ImportState.Applying, null, null, null, null, null, CancellationToken.None);
        try
        {
            var counters = await RunAsync(importId, PlanMode.Apply, progress, cancellationToken, requireShown);
            await _catalog.RecordPeerAsync(import.Origin, import.OriginLabel, import.Sequence, import.PackageId, CancellationToken.None);
            await _catalog.UpdateImportAsync(importId, ImportState.Completed, counters.ToJson(), null, null, null, null, CancellationToken.None);
            TryDelete(import.PackagePath);
            _logger.LogInformation("Applied import {ImportId}: {Created} created, {Updated} updated, {Same} unchanged, {Conflicts} conflicts decided, {Stale} changed since review",
                importId, counters.ItemsCreated, counters.ItemsUpdated, counters.ItemsSame, counters.ConflictsApplied, counters.ChangedSinceReview);
            return counters;
        }
        catch (OperationCanceledException)
        {
            await _catalog.UpdateImportAsync(importId, ImportState.Interrupted, null, null, null, null, "Cancelled while applying; applied batches are kept and the rest can be resumed.", CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is IOException or PortablePackageException or InvalidOperationException or UnauthorizedAccessException)
        {
            await _catalog.UpdateImportAsync(importId, ImportState.Interrupted, null, null, null, null, Truncate(ex.Message), CancellationToken.None);
            throw;
        }
    }

    /// <summary>Discards a review (its private package copy is deleted). An applied import cannot be undone this way.</summary>
    public async Task DiscardAsync(Guid importId, CancellationToken cancellationToken = default)
    {
        var import = await RequireImportAsync(importId, cancellationToken);
        if (import.State is ImportState.Applying)
        {
            throw new InvalidOperationException("An import that is being applied cannot be discarded.");
        }

        if (import.State is ImportState.Review or ImportState.Interrupted or ImportState.Failed)
        {
            await _catalog.UpdateImportAsync(importId, ImportState.Discarded, null, null, null, null, null, cancellationToken);
        }

        TryDelete(import.PackagePath);
    }

    public Task<IReadOnlyList<ImportRecord>> ListAsync(int limit = 20, CancellationToken cancellationToken = default) => _catalog.ListImportsAsync(limit, cancellationToken);

    /// <summary>Start-up: an import left "applying" by a crash becomes "interrupted" (resumable from its committed cursor).</summary>
    public async Task<int> RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        var count = 0;
        foreach (var import in await _catalog.ListImportsAsync(200, cancellationToken))
        {
            if (import.State == ImportState.Applying)
            {
                await _catalog.UpdateImportAsync(import.Id, ImportState.Interrupted, null, null, null, null,
                    "ArchiveX closed while this import was being applied. The batches applied before are kept; resume to finish.", cancellationToken);
                count++;
            }
        }

        return count;
    }

    // ------------------------------------------------------------------ the one code path of analysis and apply
    private async Task<ImportCounters> RunAsync(Guid importId, PlanMode mode, IProgress<SyncProgress>? progress, CancellationToken ct, bool requireShown = false)
    {
        var import = await RequireImportAsync(importId, ct);
        var options = ParseOptions(import.OptionsJson);
        var identity = RequireIdentity();
        var defs = await _catalog.ReadDefinitionsAsync(import.Origin, ct);
        var counters = mode == PlanMode.Apply && import.Cursor > 0 ? ImportCounters.FromJson(import.SummaryJson) : null;
        var resumeFrom = mode == PlanMode.Apply ? import.Cursor : 0;
        if (mode == PlanMode.Analyze)
        {
            await _catalog.StartAnalysisAsync(importId, ct); // conflicts and reviewed changes cleared, revision + 1 (CHECK2-007)
        }

        using var reader = PortablePackageReader.Open(import.PackagePath);
        var manifest = reader.Manifest;
        var authenticated = IsPeerAuthenticated(import) && manifest.OriginDeviceId == import.Origin;
        var planner = new ImportPlanner(manifest, identity.DeviceId, options, defs, mode) { RequireShown = requireShown, PeerAuthenticated = authenticated };
        var tags = new List<PortableTag>();
        var collections = new List<PortableCollection>();
        var itemBatch = new List<PortablePackageRecord>();
        var tombstones = new List<PortableTombstone>();
        var definitionsDone = false;
        long position = 0;
        long processed = 0;
        var total = manifest.Counts.Items + manifest.Counts.Tombstones;

        // Definitions (bounded) are planned once per run; on a resumed apply they are planned again to rebuild the id maps (already
        // applied changes now compare as unchanged) and their counts were recorded by the interrupted run.
        async Task FlushDefinitionsAsync(long lastDefinitionPosition)
        {
            definitionsDone = true;
            if (mode == PlanMode.Apply)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var t in tags)
                {
                    keys.Add("t:" + t.Id.ToString("D"));
                    if (defs.TagIdMap.TryGetValue(t.Id, out var mapped))
                    {
                        keys.Add("t:" + mapped.ToString("D"));
                    }

                    if (defs.TagsByNameKey.TryGetValue(t.Name.ToUpperInvariant(), out var byName))
                    {
                        keys.Add("t:" + byName.ToString("D"));
                    }
                }

                keys.UnionWith(collections.Select(c => "c:" + c.Id.ToString("D")));
                var stored = await _catalog.ReadConflictsForAsync(importId, keys, ct);
                planner.StoredConflict = (key, field) => stored.GetValueOrDefault((key, field));
                var reviewed = await _catalog.ReadChangesForAsync(importId, keys, ct);
                planner.ReviewedChange = (key, field) => reviewed.GetValueOrDefault((key, field));
            }

            var batch = NewBatch(manifest, planner.PeerAuthenticated);
            planner.PlanTags(tags, batch);
            planner.PlanCollections(collections, f => _catalog.NormalizeIncomingFilter(f, planner.TagMap), batch);
            if (mode == PlanMode.Analyze)
            {
                await SaveAnalysisAsync(importId, planner, ct);
                return;
            }

            var leftAlone = await _catalog.ApplyBatchAsync(importId, batch, Math.Max(resumeFrom, lastDefinitionPosition), ct);
            if (counters is not null)
            {
                planner.ResetCounters();
            }

            planner.Counters.ChangedSinceReview += leftAlone; // RA-03: changed here between planning and writing
        }

        foreach (var record in reader.ReadRecords(ct))
        {
            position++;
            switch (record)
            {
                case PortableTag t:
                    tags.Add(t);
                    continue;
                case PortableCollection c:
                    collections.Add(c);
                    continue;
                case PortableSource:
                    continue;
            }

            if (!definitionsDone)
            {
                await FlushDefinitionsAsync(position - 1);
            }

            if (position <= resumeFrom)
            {
                processed++;
                continue; // committed before an interruption
            }

            if (record is PortableItem item)
            {
                itemBatch.Add(new PortablePackageRecord(item, position));
                if (itemBatch.Count >= BatchSize)
                {
                    await FlushItemsAsync(importId, planner, mode, manifest, options, itemBatch, counters, ct);
                    processed += itemBatch.Count;
                    itemBatch.Clear();
                    progress?.Report(new SyncProgress(mode == PlanMode.Apply ? SyncPhase.Applying : SyncPhase.Analyzing, processed, total));
                }
            }
            else if (record is PortableTombstone tombstone)
            {
                if (itemBatch.Count > 0)
                {
                    await FlushItemsAsync(importId, planner, mode, manifest, options, itemBatch, counters, ct);
                    processed += itemBatch.Count;
                    itemBatch.Clear();
                }

                tombstones.Add(tombstone);
                if (tombstones.Count >= BatchSize)
                {
                    await FlushTombstonesAsync(importId, planner, mode, manifest, tombstones, position, counters, ct);
                    processed += tombstones.Count;
                    tombstones.Clear();
                }
            }
        }

        if (!definitionsDone)
        {
            await FlushDefinitionsAsync(position);
        }

        if (itemBatch.Count > 0)
        {
            await FlushItemsAsync(importId, planner, mode, manifest, options, itemBatch, counters, ct);
            processed += itemBatch.Count;
        }

        if (tombstones.Count > 0)
        {
            await FlushTombstonesAsync(importId, planner, mode, manifest, tombstones, position, counters, ct);
            processed += tombstones.Count;
        }

        progress?.Report(new SyncProgress(mode == PlanMode.Apply ? SyncPhase.Applying : SyncPhase.Analyzing, processed, total));
        var result = counters is null ? planner.Counters : Add(counters, planner.Counters);
        if (mode == PlanMode.Analyze)
        {
            var conflictCount = (await _catalog.CountConflictsAsync(importId, ct)).Values.Sum(c => c.Total);
            await _catalog.UpdateImportAsync(importId, ImportState.Review, result.ToJson(), 0, conflictCount, result.Placeholders, null, ct);
        }

        return result;
    }

    private sealed record PortablePackageRecord(PortableItem Item, long Position);

    private static ImportBatch NewBatch(PortableManifest manifest, bool peerAuthenticated) =>
        new() { Origin = manifest.OriginDeviceId, Sequence = manifest.Sequence, PeerAuthenticated = peerAuthenticated };

    private async Task SaveAnalysisAsync(Guid importId, ImportPlanner planner, CancellationToken ct)
    {
        if (planner.NewConflicts.Count > 0)
        {
            await _catalog.SaveConflictsAsync(importId, planner.NewConflicts, ct);
            planner.NewConflicts.Clear();
        }

        if (planner.NewChanges.Count > 0)
        {
            await _catalog.SaveChangesAsync(importId, planner.NewChanges, ct);
            planner.NewChanges.Clear();
        }
    }

    private async Task FlushItemsAsync(Guid importId, ImportPlanner planner, PlanMode mode, PortableManifest manifest, ImportOptions options, List<PortablePackageRecord> records, ImportCounters? before, CancellationToken ct)
    {
        var queries = records.Select(r => new ItemMatchQuery(r.Item.Id, r.Item.Aliases,
            r.Item.Locations.Where(l => options.SourceMap.ContainsKey(l.SourceId)).Select(l => (options.SourceMap[l.SourceId], l.RelativePath, l.SizeBytes)).ToList(),
            r.Item.ContentSha256)).ToList();
        var matches = (await _catalog.MatchItemsAsync(queries, options.MatchByContent, ct)).ToDictionary(m => m.IncomingId);
        var localIds = matches.Values.Where(m => m.LocalId is not null).Select(m => m.LocalId!.Value).Distinct().ToList();
        var locals = await _catalog.ReadLocalItemsAsync(localIds, manifest.OriginDeviceId, ct);
        var batch = NewBatch(manifest, planner.PeerAuthenticated);
        if (mode == PlanMode.Apply)
        {
            var keys = localIds.Select(id => "i:" + id.ToString("D")).Concat(records.Select(r => "i:" + r.Item.Id.ToString("D"))).Distinct().ToList();
            var stored = await _catalog.ReadConflictsForAsync(importId, keys, ct);
            planner.StoredConflict = (key, field) => stored.GetValueOrDefault((key, field));
            var reviewed = await _catalog.ReadChangesForAsync(importId, keys, ct);
            planner.ReviewedChange = (key, field) => reviewed.GetValueOrDefault((key, field));
        }

        planner.PlanItems(records.Select(r => r.Item).ToList(), matches, locals, batch);
        if (mode == PlanMode.Analyze)
        {
            await SaveAnalysisAsync(importId, planner, ct);
            return;
        }

        var cursor = records[^1].Position;
        planner.Counters.ChangedSinceReview += await _catalog.ApplyBatchAsync(importId, batch, cursor, ct); // RA-03: compare-on-old-value
        await _catalog.UpdateImportAsync(importId, ImportState.Applying, (before is null ? planner.Counters : Add(before, planner.Counters)).ToJson(), null, null, null, null, CancellationToken.None);
        AfterBatchHook?.Invoke(cursor);
    }

    private async Task FlushTombstonesAsync(Guid importId, ImportPlanner planner, PlanMode mode, PortableManifest manifest, List<PortableTombstone> tombstones, long position, ImportCounters? before, CancellationToken ct)
    {
        var itemIds = tombstones.Where(t => t.Kind == TombstoneKind.Item).Select(t => t.Id).ToList();
        var locals = await _catalog.ReadLocalItemsAsync(itemIds, manifest.OriginDeviceId, ct);
        var batch = NewBatch(manifest, planner.PeerAuthenticated);
        if (mode == PlanMode.Apply)
        {
            var keys = tombstones.Select(t => (t.Kind == TombstoneKind.Tag ? "t:" : t.Kind == TombstoneKind.Collection ? "c:" : "i:") + t.Id.ToString("D")).ToList();
            var stored = await _catalog.ReadConflictsForAsync(importId, keys, ct);
            planner.StoredConflict = (key, field) => stored.GetValueOrDefault((key, field));
            var reviewed = await _catalog.ReadChangesForAsync(importId, keys, ct);
            planner.ReviewedChange = (key, field) => reviewed.GetValueOrDefault((key, field));
        }

        planner.PlanTombstones(tombstones, locals, batch);
        if (mode == PlanMode.Analyze)
        {
            await SaveAnalysisAsync(importId, planner, ct);
            return;
        }

        planner.Counters.ChangedSinceReview += await _catalog.ApplyBatchAsync(importId, batch, position, ct);
        AfterBatchHook?.Invoke(position);
    }

    private static ImportCounters Add(ImportCounters a, ImportCounters b)
    {
        var result = new ImportCounters();
        foreach (var p in typeof(ImportCounters).GetProperties())
        {
            p.SetValue(result, (long)p.GetValue(a)! + (long)p.GetValue(b)!);
        }

        return result;
    }

    private DeviceIdentity RequireIdentity()
    {
        var identity = _identity.GetIdentity();
        return identity.IsUsable
            ? identity
            : throw new InvalidOperationException("This device's identity must be renewed before metadata can be imported (the data folder appears to have been copied from another installation).");
    }

    private async Task<ImportRecord> RequireImportAsync(Guid importId, CancellationToken ct) =>
        await _catalog.GetImportAsync(importId, ct) ?? throw new InvalidOperationException($"Import {importId} does not exist.");

    /// <param name="receivedFrom">
    /// SR-04: the device an authenticated LAN session delivered the package from (set by <see cref="OpenReceivedAsync"/> only), or null
    /// for a file. Kept with the import's options in this catalog (schema unchanged); an import recorded before has none: a file.
    /// </param>
    internal static string SerializeOptions(ImportOptions options, Guid? receivedFrom) => JsonSerializer.Serialize(new OptionsDto
    {
        SourceMap = options.SourceMap.ToDictionary(kv => kv.Key.ToString("D"), kv => kv.Value.ToString("D")),
        CreateUnmatched = options.CreateUnmatched,
        MatchByContent = options.MatchByContent,
        ApplyDeletions = options.ApplyDeletions,
        ReceivedFrom = receivedFrom?.ToString("D"),
    }, JsonOptions);

    /// <summary>SR-04: the authenticated sender recorded when the import was opened, or null (opened from a file).</summary>
    private static Guid? ReceivedFrom(ImportRecord import)
    {
        if (string.IsNullOrEmpty(import.OptionsJson))
        {
            return null;
        }

        var dto = JsonSerializer.Deserialize<OptionsDto>(import.OptionsJson, JsonOptions);
        return Guid.TryParseExact(dto?.ReceivedFrom, "D", out var peer) ? peer : null;
    }

    /// <summary>SR-04: the import was opened from a package an authenticated LAN session received from the device it names.</summary>
    private static bool IsPeerAuthenticated(ImportRecord import) => ReceivedFrom(import) is { } peer && peer == import.Origin;

    internal static ImportOptions ParseOptions(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return new ImportOptions();
        }

        var dto = JsonSerializer.Deserialize<OptionsDto>(json, JsonOptions) ?? new OptionsDto();
        var map = new Dictionary<Guid, Guid>();
        foreach (var (k, v) in dto.SourceMap ?? [])
        {
            if (Guid.TryParse(k, out var foreign) && Guid.TryParse(v, out var local))
            {
                map[foreign] = local;
            }
        }

        return new ImportOptions { SourceMap = map, CreateUnmatched = dto.CreateUnmatched, MatchByContent = dto.MatchByContent, ApplyDeletions = dto.ApplyDeletions };
    }

    private sealed class OptionsDto
    {
        public Dictionary<string, string>? SourceMap { get; set; }

        public bool CreateUnmatched { get; set; } = true;

        public bool MatchByContent { get; set; } = true;

        public bool ApplyDeletions { get; set; }

        public string? ReceivedFrom { get; set; }
    }

    private static string Truncate(string message) => message.Length <= 2000 ? message : message[..2000];

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "An import package copy could not be removed");
        }
    }
}

/// <summary>CHECK2-007: the import was analysed again after the review the user saw; nothing was applied.</summary>
public sealed class StaleReviewException : InvalidOperationException
{
    public StaleReviewException()
        : base("The import was analysed again after this review was shown. Nothing was applied; review it again.")
    {
    }

    public StaleReviewException(string message)
        : base(message)
    {
    }

    public StaleReviewException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
