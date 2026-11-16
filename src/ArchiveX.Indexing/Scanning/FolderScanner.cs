using System.Diagnostics;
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
    private readonly IClock _clock;
    private readonly ILogger<FolderScanner> _logger;
    private readonly Func<string, bool> _volumeExists;

    public FolderScanner(ISourceCatalog catalog, IClock clock, ILogger<FolderScanner> logger)
        : this(catalog, clock, logger, Directory.Exists)
    {
    }

    internal FolderScanner(ISourceCatalog catalog, IClock clock, ILogger<FolderScanner> logger, Func<string, bool> volumeExists)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _volumeExists = volumeExists ?? throw new ArgumentNullException(nameof(volumeExists));
    }

    public async Task<ScanResult> ScanAsync(Guid sourceId, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var session = await _catalog.BeginScanAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var run = new Run(session, progress);
        _logger.LogInformation("Scan {Number} of {Root} started", session.ScanNumber, session.RootPath);

        if (!Directory.Exists(session.RootPath))
        {
            return await HandleUnreachableRootAsync(run, cancellationToken).ConfigureAwait(false);
        }

        var exclusions = new ExclusionMatcher(ExclusionMatcher.Defaults.Concat(session.Exclusions));
        try
        {
            await WalkAsync(run, exclusions, cancellationToken).ConfigureAwait(false);
            await FlushAsync(run, cancellationToken).ConfigureAwait(false);
            await ReconcileAsync(run, cancellationToken).ConfigureAwait(false);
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
            _logger.LogInformation("Scan of {Root} cancelled after {Files} files", session.RootPath, run.FilesSeen);
            return run.Result(ScanOutcome.Cancelled);
        }

        await _catalog.CompleteScanAsync(sourceId, AvailabilityStatus.Available, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var outcome = run.ErrorCount > 0 ? ScanOutcome.CompletedWithErrors : ScanOutcome.Completed;
        var result = run.Result(outcome);
        _logger.LogInformation(
            "Scan of {Root} finished: {Outcome}, {Files} files, {Added} added, {Updated} updated, {Moved} moved, {Missing} missing, {Errors} errors in {Duration}",
            session.RootPath, outcome, result.FilesSeen, result.Added, result.Updated, result.Moved, result.MarkedMissing, result.ErrorCount, result.Duration);
        return result;
    }

    private async Task<ScanResult> HandleUnreachableRootAsync(Run run, CancellationToken cancellationToken)
    {
        var root = run.Session.RootPath;
        var volume = Path.GetPathRoot(root);
        var volumePresent = !string.IsNullOrEmpty(volume) && _volumeExists(volume);
        var status = volumePresent ? AvailabilityStatus.Missing : AvailabilityStatus.Offline;

        var marked = await _catalog.MarkAllAsync(run.Session.SourceId, status, cancellationToken).ConfigureAwait(false);
        await _catalog.CompleteScanAsync(run.Session.SourceId, status, null, cancellationToken).ConfigureAwait(false);
        if (status == AvailabilityStatus.Missing)
        {
            run.MarkedMissing = marked;
        }

        _logger.LogWarning("Source root {Root} is unreachable ({Status}); {Count} location(s) marked, nothing deleted", root, status, marked);
        return run.Result(volumePresent ? ScanOutcome.SourceMissing : ScanOutcome.SourceOffline);
    }

    private async Task WalkAsync(Run run, ExclusionMatcher exclusions, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(run.Session.RootPath);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            var files = new List<FileInfo>();
            if (!ListDirectory(run, directory, exclusions, pending, files))
            {
                continue;
            }

            // First scan of a source: nothing can be known yet (sources never overlap, and every folder is visited once),
            // so the per-folder lookup is skipped (Phase 8: one database round trip per folder saved).
            var known = run.Session.HadLocations
                ? (await _catalog.GetKnownInDirectoryAsync(run.Session.SourceId, directory, cancellationToken).ConfigureAwait(false))
                    .ToDictionary(k => PathKey.From(k.Path), StringComparer.Ordinal)
                : NoneKnown;

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ScannedFile scanned;
                try
                {
                    scanned = new ScannedFile(file.FullName, file.Length, TruncateToMilliseconds(file.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    run.RecordError(file.FullName, ex.Message);
                    continue;
                }

                run.FilesSeen++;
                if (known.Remove(PathKey.From(scanned.Path), out var existing))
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
                    }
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
        }
    }

    /// <summary>Lists one directory. Returns false when it could not be read at all.</summary>
    private static bool ListDirectory(Run run, string directory, ExclusionMatcher exclusions, Stack<string> pending, List<FileInfo> files)
    {
        IEnumerator<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Enumeration).GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            run.MarkInaccessible(directory, ex.Message);
            return false;
        }

        using (entries)
        {
            while (true)
            {
                FileSystemInfo entry;
                try
                {
                    if (!entries.MoveNext())
                    {
                        break;
                    }

                    entry = entries.Current;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // Partially listed: what we have is used, the rest of the folder counts as inaccessible.
                    run.MarkInaccessible(directory, ex.Message);
                    break;
                }

                if (exclusions.IsExcluded(entry.Name))
                {
                    run.Excluded++;
                    continue;
                }

                if (IsLink(entry))
                {
                    run.SkippedLinks++;
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    pending.Push(entry.FullName);
                }
                else if (entry is FileInfo file)
                {
                    files.Add(file);
                }
            }
        }

        return true;
    }

    /// <summary>Symbolic links and junctions. Cloud-file placeholders are reparse points too but are not links.</summary>
    private static bool IsLink(FileSystemInfo entry)
    {
        try
        {
            return (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.LinkTarget is not null;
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

        var moves = MatchMoves(run.MoveCandidates, missing);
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

    /// <summary>
    /// A new file is treated as a moved/renamed known file only when size and modification time match,
    /// it keeps either its name or its folder, and the pairing is unambiguous in both directions.
    /// </summary>
    internal static Dictionary<ScannedFile, KnownLocation> MatchMoves(IReadOnlyList<ScannedFile> newFiles, IReadOnlyList<KnownLocation> missing)
    {
        var result = new Dictionary<ScannedFile, KnownLocation>();
        if (newFiles.Count == 0 || missing.Count == 0)
        {
            return result;
        }

        var bySignature = missing
            .Where(m => m.LastWriteUtc is not null)
            .GroupBy(m => (m.SizeBytes, m.LastWriteUtc!.Value))
            .ToDictionary(g => g.Key, g => g.ToList());

        var proposals = new Dictionary<ScannedFile, KnownLocation>();
        var claims = new Dictionary<Guid, int>();
        foreach (var file in newFiles)
        {
            if (!bySignature.TryGetValue((file.SizeBytes, file.LastWriteUtc), out var candidates))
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
        run.Pending = _catalog.ApplyScanBatchAsync(run.Session, batch, cancellationToken);
    }

    private static async Task AwaitPendingAsync(Run run)
    {
        if (run.Pending is { } pending)
        {
            run.Pending = null;
            Record(run, await pending.ConfigureAwait(false));
        }
    }

    /// <summary>After a failure or cancellation: lets an in-flight batch finish (or fail) before the scan returns.</summary>
    private async Task DrainAsync(Run run)
    {
        if (run.Pending is not { } pending)
        {
            return;
        }

        run.Pending = null;
        try
        {
            Record(run, await pending.ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.Data.Common.DbException)
        {
            _logger.LogInformation(ex, "A pending scan batch of {Root} did not complete", run.Session.RootPath);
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

    private sealed class BatchBuilder
    {
        public List<ScannedFile> NewFiles { get; } = [];

        public List<LocationUpdate> Changed { get; } = [];

        public List<LocationUpdate> Moved { get; } = [];

        public List<Guid> Seen { get; } = [];

        public List<LocationStatus> StatusChanges { get; } = [];

        public int Count => NewFiles.Count + Changed.Count + Moved.Count + Seen.Count + StatusChanges.Count;

        public ScanBatch Build() => new()
        {
            NewFiles = NewFiles,
            Changed = Changed,
            Moved = Moved,
            Seen = Seen,
            StatusChanges = StatusChanges,
        };
    }

    private sealed class Run(ScanSession session, IProgress<ScanProgress>? progress)
    {
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly List<ScanError> _errors = [];
        private readonly HashSet<string> _inaccessible = new(StringComparer.Ordinal);
        private long _lastReportTicks = long.MinValue / 2; // first report is sent immediately

        public ScanSession Session { get; } = session;

        public BatchBuilder Batch { get; set; } = new();

        public List<ScannedFile> MoveCandidates { get; } = [];

        public long FilesSeen { get; set; }

        public long Added { get; set; }

        public long Updated { get; set; }

        public long Moved { get; set; }

        public long MarkedMissing { get; set; }

        public long MarkedInaccessible { get; set; }

        public long Excluded { get; set; }

        public long SkippedLinks { get; set; }

        public long ErrorCount { get; private set; }

        /// <summary>The batch being committed while the walk continues (at most one).</summary>
        public Task<ScanBatchResult>? Pending { get; set; }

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
            if (progress is null)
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
            progress?.Report(new ScanProgress(FilesSeen, Added, null));
            return new ScanResult(Session.SourceId, outcome, FilesSeen, Added, Updated, Moved, MarkedMissing, MarkedInaccessible,
                Excluded, SkippedLinks, _errors.ToArray(), ErrorCount, _stopwatch.Elapsed);
        }

        private static string TrimSeparator(string key) => key.Length > 1 && key.EndsWith('\\') ? key[..^1] : key;
    }
}
