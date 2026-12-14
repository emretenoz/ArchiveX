using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Security;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.FileOperations;

/// <summary>
/// Turns a request into rows (ADR-144). It reads the catalog and probes the disk but changes nothing. Whole-request problems (an
/// unusable destination) throw <see cref="FileOperationPlanException"/>; everything about one file becomes that file's row with an
/// <see cref="OperationIssue"/>, so the preview shows exactly what will and will not happen. The job later re-checks every fact the
/// row records before it changes anything, because the disk may change between preview and execution.
/// </summary>
public sealed partial class FileOperationPlanner
{
    private const int CandidateChunk = 500;
    private const int MaxKeepBothAttempts = 9_999;

    private readonly IFileOperationStore _store;
    private readonly IFileOperationFileSystem _fs;
    private readonly IClock _clock;
    private readonly IAppPaths _paths;
    private readonly FileOperationOptions _options;

    private readonly PathProtection _protection;

    public FileOperationPlanner(IFileOperationStore store, IFileOperationFileSystem fs, IClock clock, IAppPaths paths, FileOperationOptions options,
        PathProtection protection)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _protection = protection ?? throw new ArgumentNullException(nameof(protection));
    }

    public async Task<FileOperationPlan> PlanAsync(FileOperationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind) || !Enum.IsDefined(request.Policy))
        {
            throw new ArgumentException("Unknown operation kind or conflict policy.", nameof(request));
        }

        if (request.Kind == FileOperationKind.Undo)
        {
            return await PlanUndoAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (request.UndoOf is not null || (request.Rename is not null && request.Kind != FileOperationKind.Rename))
        {
            throw new ArgumentException("Naming rules belong to a rename and an operation to undo belongs to an undo.", nameof(request));
        }

        if (request.Targets is null || request.Targets.Count == 0)
        {
            throw new FileOperationPlanException(PlanProblem.NoTargets, "Nothing is selected.");
        }

        if (request.Targets.Count > _options.MaxTargets)
        {
            throw new FileOperationPlanException(PlanProblem.TooManyTargets,
                string.Create(CultureInfo.InvariantCulture, $"At most {_options.MaxTargets:N0} files can be planned at once."));
        }

        if (request.Kind == FileOperationKind.Rename)
        {
            return await PlanRenameAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var sources = await _store.ListSourcesAsync(cancellationToken).ConfigureAwait(false);
        var vaultRoot = await _store.GetVaultRootAsync(cancellationToken).ConfigureAwait(false);
        var destination = request.Kind == FileOperationKind.Recycle
            ? (request.Destination is null ? null : throw new FileOperationPlanException(PlanProblem.UnexpectedDestination, "Sending to the Recycle Bin has no destination."))
            : ValidateDestination(request, sources, vaultRoot);

        if (destination?.Source is { } into
            && await IsExcludedAsync([], into, destination.Path, vaultRoot, cancellationToken).ConfigureAwait(false))
        {
            if (request.Kind == FileOperationKind.Move)
            {
                throw new FileOperationPlanException(PlanProblem.DestinationProtected, "The destination is in a folder excluded from the library. Choose another folder.");
            }

            destination = destination with { Source = null }; // copied, but not catalogued
        }

        var context = new PlanContext(request, sources, vaultRoot, destination);
        var candidates = await LoadAsync(request.Targets, cancellationToken).ConfigureAwait(false);
        if (destination is not null)
        {
            var primaryKeys = new List<string>();
            foreach (var target in request.Targets)
            {
                if (candidates.TryGetValue(target.ItemId, out var c) && FileNameFor(c, target) is { } name && PathPolicy.IsSafeName(name))
                {
                    primaryKeys.Add(PathKey.From(Path.Combine(destination.Path, name)));
                }
            }

            foreach (var chunk in primaryKeys.Distinct(StringComparer.Ordinal).Chunk(CandidateChunk))
            {
                context.Catalogued.UnionWith(await _store.FindCataloguedPathKeysAsync(chunk, cancellationToken).ConfigureAwait(false));
            }
        }

        var items = new List<PlannedItem>(request.Targets.Count);
        var seq = 0;
        foreach (var target in request.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidates.TryGetValue(target.ItemId, out var candidate);
            var row = request.Kind == FileOperationKind.Recycle
                ? await PlanRecycleAsync(seq, target, candidate, context, cancellationToken).ConfigureAwait(false)
                : await PlanTransferAsync(seq, target, candidate, context, cancellationToken).ConfigureAwait(false);
            items.Add(row);
            seq++;
        }

        var sourceIds = items.Where(i => i.Action != OperationItemAction.Skip && i.SourceSourceId is not null).Select(i => i.SourceSourceId!.Value)
            .Concat(destination?.Source is { } s ? [s.Id] : [])
            .Distinct().Order().ToList();
        return new FileOperationPlan
        {
            Id = Guid.CreateVersion7(),
            Kind = request.Kind,
            Policy = request.Policy,
            Destination = destination?.Path,
            DestinationSourceId = destination?.Source?.Id,
            Items = items,
            BytesPlanned = context.BytesPlanned,
            CreatedUtc = _clock.UtcNow,
            SourceIds = sourceIds,
        };
    }

    // ------------------------------------------------------------------ destination

    private sealed record Destination(string Path, OperationSourceInfo? Source, VolumeFacts? Volume);

    private Destination ValidateDestination(FileOperationRequest request, IReadOnlyList<OperationSourceInfo> sources, string vaultRoot)
    {
        if (string.IsNullOrWhiteSpace(request.Destination))
        {
            throw new FileOperationPlanException(PlanProblem.DestinationRequired, "Choose a destination folder.");
        }

        var check = PathPolicy.Check(request.Destination);
        if (!check.IsValid)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationInvalid, PathPolicy.Describe(check, "destination folder"));
        }

        var path = Path.TrimEndingDirectorySeparator(check.FullPath!);
        if (path.EndsWith(':'))
        {
            path += "\\";
        }

        var facts = _fs.Probe(path);
        if (!facts.Exists)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationMissing, "The destination folder does not exist (or its drive is not connected).");
        }

        if (!facts.IsDirectory)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationInvalid, "The destination is a file, not a folder.");
        }

        if (facts.IsReparsePoint)
        {
            // A link could be re-pointed between the preview and the copy; the user picks the real folder instead (ADR-147).
            throw new FileOperationPlanException(PlanProblem.DestinationIsLink,
                "The destination is a link, junction or mount point. Choose the folder it points to instead.");
        }

        if (SafeFileSystem.IsWithinResolved(_paths.Root, path) || SafeFileSystem.IsWithinResolved(vaultRoot, path))
        {
            throw new FileOperationPlanException(PlanProblem.DestinationInsideLibraryData,
                "The destination is inside ArchiveX's own data folder or vault. Choose another folder.");
        }

        if (_protection.Classify(path, vaultRoot) != ProtectionKind.None)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationProtected,
                "The destination is a system folder or one of ArchiveX's own folders. Choose another folder.");
        }

        var source = sources.Where(s => s.State != SourceState.Removed && SafeFileSystem.IsWithinResolved(s.RootPath, path))
            .OrderByDescending(s => s.RootPath.Length).FirstOrDefault();
        if (request.Kind == FileOperationKind.Move && source is null)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationNotInSource,
                "Files can only be moved into a folder ArchiveX watches (a registered folder or one below it), so they stay in the library.");
        }

        if (source is not null && source.State != SourceState.Available)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationSourceUnavailable,
                "The destination belongs to a registered folder that is not available right now.");
        }

        var volume = _fs.GetVolume(path);
        if (source?.IsReadOnly == true || volume?.IsReadOnly == true)
        {
            throw new FileOperationPlanException(PlanProblem.DestinationReadOnly, "The destination drive is read-only.");
        }

        return new Destination(path, source, volume);
    }

    // ------------------------------------------------------------------ copy and move

    private sealed class PlanContext(FileOperationRequest request, IReadOnlyList<OperationSourceInfo> sources, string vaultRoot, Destination? destination)
    {
        public FileOperationRequest Request { get; } = request;

        public Dictionary<Guid, OperationSourceInfo> Sources { get; } = sources.ToDictionary(s => s.Id);

        public string VaultRoot { get; } = vaultRoot;

        public Destination? Destination { get; } = destination;

        /// <summary>Destination names taken by earlier rows of this plan (case-insensitive, as NTFS compares them).</summary>
        public HashSet<string> Taken { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Catalogued { get; } = new(StringComparer.Ordinal);

        public Dictionary<Guid, VolumeFacts?> SourceVolumes { get; } = [];

        public Dictionary<string, IReadOnlyList<SurvivorCopy>> Survivors { get; } = new(StringComparer.Ordinal);

        public HashSet<Guid> BatchLocations { get; } = request.Targets.Where(t => t.LocationId is not null).Select(t => t.LocationId!.Value).ToHashSet();

        public long BytesPlanned { get; set; }
    }

    private async Task<PlannedItem> PlanTransferAsync(int seq, OperationTarget target, OperationCandidate? candidate, PlanContext ctx, CancellationToken cancellationToken)
    {
        var name = candidate?.DisplayName ?? target.ItemId.ToString("D");
        PlannedItem Skip(OperationIssue issue, CandidateLocation? at = null) => new()
        {
            Seq = seq, ItemId = target.ItemId, LocationId = at?.LocationId, DisplayName = name, Action = OperationItemAction.Skip, Issue = issue,
            SourcePath = at?.Path, SourceSourceId = at?.SourceId,
        };

        if (candidate is null)
        {
            return Skip(OperationIssue.SourceMissing);
        }

        if (candidate.Trashed)
        {
            return Skip(OperationIssue.ItemTrashed);
        }

        var move = ctx.Request.Kind == FileOperationKind.Move;
        var location = ChooseLocation(candidate, target, ctx, allowManaged: !move);
        if (location is null)
        {
            var referenced = candidate.Locations.Where(l => l.Kind == StorageKind.Referenced).ToList();
            if (move && referenced.Count == 0)
            {
                return Skip(OperationIssue.NotReferenced);
            }

            return Skip(referenced.Any(l => l.SourceId is { } sid && ctx.Sources.TryGetValue(sid, out var s) && s.State != SourceState.Available)
                || referenced.Any(l => l.Availability == AvailabilityStatus.Offline) ? OperationIssue.SourceOffline : OperationIssue.NoAvailableCopy);
        }

        var sourcePath = location.Kind == StorageKind.Managed
            ? Path.Combine(ctx.VaultRoot, ManagedBlob.RelativePathFor(ContentHash.Parse(location.BlobHash!)).Replace('/', Path.DirectorySeparatorChar))
            : location.Path!;
        if (TryProbe(sourcePath, out var facts) is { } probeIssue)
        {
            return Skip(probeIssue, location);
        }

        if (!facts.Exists)
        {
            return Skip(OperationIssue.SourceMissing, location);
        }

        if (facts.IsLink || facts.IsDirectory)
        {
            return Skip(OperationIssue.SourceIsLink, location);
        }

        if (facts.IsReparsePoint)
        {
            // Cloud placeholders and other non-link reparse points: copying would download the file; ArchiveX never recalls on its own.
            return Skip(OperationIssue.SourceOffline, location);
        }

        var fileName = FileNameFor(candidate, target, location);
        if (fileName is null || !PathPolicy.IsSafeName(fileName))
        {
            return Skip(OperationIssue.InvalidName, location);
        }

        // Copying a file out of a system folder is harmless; moving it away is not.
        if (move && IsProtected(sourcePath, ctx.VaultRoot))
        {
            return Skip(OperationIssue.ProtectedLocation, location);
        }

        var dest = ctx.Destination!;
        if (move && PathKey.From(Path.GetDirectoryName(sourcePath) ?? sourcePath) == PathKey.From(dest.Path))
        {
            return Skip(OperationIssue.SameLocation, location);
        }

        // Conflicts: an existing file or folder on disk, a catalogued path (even a Missing one), or an earlier row of this plan.
        var (finalName, renamed, conflict) = await ResolveNameAsync(fileName, ctx, cancellationToken).ConfigureAwait(false);
        if (finalName is null)
        {
            return Skip(conflict, location);
        }

        var destinationPath = Path.Combine(dest.Path, finalName);
        var destinationCheck = PathPolicy.Check(destinationPath);
        if (!destinationCheck.IsValid)
        {
            return Skip(destinationCheck.Problem == PathProblem.TooLong ? OperationIssue.PathTooLong : OperationIssue.InvalidName, location);
        }

        var action = OperationItemAction.Copy;
        var issue = OperationIssue.None;
        if (move)
        {
            var sameVolume = !_options.ForceCrossVolume && SameVolume(SourceVolume(location, sourcePath, ctx), dest.Volume);
            action = sameVolume ? OperationItemAction.Rename : OperationItemAction.CopyThenRecycle;
            if (!sameVolume && !_fs.CanRecycle(sourcePath))
            {
                // Planned and shown as a warning: the verified copy is made and the original stays (ADR-145, never a permanent delete).
                issue = OperationIssue.NoRecycleBin;
            }
        }

        if (action != OperationItemAction.Rename)
        {
            var needed = ctx.BytesPlanned + facts.Size + _options.FreeSpaceMargin;
            if (dest.Volume?.FreeBytes is long free && needed > free)
            {
                return Skip(OperationIssue.InsufficientSpace, location);
            }

            ctx.BytesPlanned += facts.Size;
        }

        ctx.Taken.Add(finalName);
        return new PlannedItem
        {
            Seq = seq,
            ItemId = candidate.ItemId,
            LocationId = location.LocationId,
            DisplayName = name,
            Action = action,
            Issue = issue,
            Renamed = renamed,
            SourcePath = sourcePath,
            SourceSourceId = location.SourceId,
            SourceSize = facts.Size,
            SourceWriteUtc = facts.LastWriteUtc,
            SourceFileId = facts.FileId,
            SourceVolumeSerial = facts.VolumeSerial,
            DestinationPath = destinationPath,
            ExpectedHash = location.Kind == StorageKind.Managed ? location.BlobHash : null,
        };
    }

    private static CandidateLocation? ChooseLocation(OperationCandidate candidate, OperationTarget target, PlanContext ctx, bool allowManaged)
    {
        bool Usable(CandidateLocation l) =>
            l.Kind == StorageKind.Managed ? allowManaged
            : l.Availability == AvailabilityStatus.Available && l.Path is not null
              && (l.SourceId is not { } sid || (ctx.Sources.TryGetValue(sid, out var s) && s.State == SourceState.Available));

        if (target.LocationId is { } wanted)
        {
            return candidate.Locations.FirstOrDefault(l => l.LocationId == wanted && Usable(l));
        }

        // A referenced copy first (it is the user's own file and the one a move relocates), then the vault copy.
        return candidate.Locations.Where(l => l.Kind == StorageKind.Referenced).FirstOrDefault(Usable)
            ?? candidate.Locations.FirstOrDefault(l => l.Kind == StorageKind.Managed && Usable(l));
    }

    private static string? FileNameFor(OperationCandidate candidate, OperationTarget target, CandidateLocation? location = null)
    {
        location ??= target.LocationId is { } id ? candidate.Locations.FirstOrDefault(l => l.LocationId == id)
            : candidate.Locations.FirstOrDefault(l => l.Kind == StorageKind.Referenced) ?? (candidate.Locations.Count > 0 ? candidate.Locations[0] : null);
        return location?.Kind == StorageKind.Referenced && location.Path is { } p ? Path.GetFileName(p) : candidate.DisplayName;
    }

    private async Task<(string? Name, bool Renamed, OperationIssue Conflict)> ResolveNameAsync(string fileName, PlanContext ctx, CancellationToken cancellationToken)
    {
        var dest = ctx.Destination!.Path;
        bool TakenOnDisk(string n) => _fs.Probe(Path.Combine(dest, n)).Exists;
        var inBatch = ctx.Taken.Contains(fileName);
        if (!inBatch && !TakenOnDisk(fileName) && !ctx.Catalogued.Contains(PathKey.From(Path.Combine(dest, fileName))))
        {
            return (fileName, false, OperationIssue.None);
        }

        var conflict = inBatch ? OperationIssue.DuplicateTargetInBatch : OperationIssue.DestinationExists;
        if (ctx.Request.Policy == ConflictPolicy.Skip)
        {
            return (null, false, conflict);
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var n = 2; n <= MaxKeepBothAttempts; n++)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"{stem} ({n}){extension}");
            if (ctx.Taken.Contains(candidate) || !PathPolicy.IsSafeName(candidate) || TakenOnDisk(candidate))
            {
                continue;
            }

            var key = PathKey.From(Path.Combine(dest, candidate));
            if ((await _store.FindCataloguedPathKeysAsync([key], cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                continue;
            }

            return (candidate, true, OperationIssue.None);
        }

        return (null, false, conflict);
    }

    private VolumeFacts? SourceVolume(CandidateLocation location, string path, PlanContext ctx)
    {
        // Files of one registered folder share its volume: scans never enter mount points or links, so nothing below a source root is
        // catalogued from another volume.
        if (location.SourceId is not { } id)
        {
            return _fs.GetVolume(path);
        }

        if (!ctx.SourceVolumes.TryGetValue(id, out var volume))
        {
            volume = _fs.GetVolume(path);
            ctx.SourceVolumes[id] = volume;
        }

        return volume;
    }

    /// <summary>
    /// One rename can move the file only within one volume as Windows names it: the same serial number and the same volume path. A local
    /// path and the same disk reached through a share (or a <c>subst</c> drive) count as different, which is the safe direction: the
    /// file is then copied and verified instead of a rename that Windows would refuse.
    /// </summary>
    public static bool SameVolume(VolumeFacts? a, VolumeFacts? b) =>
        a is not null && b is not null && a.Serial is not null && a.Serial == b.Serial
        && string.Equals(a.VolumePath, b.VolumePath, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ recycle (duplicate clean-up)

    private async Task<PlannedItem> PlanRecycleAsync(int seq, OperationTarget target, OperationCandidate? candidate, PlanContext ctx, CancellationToken cancellationToken)
    {
        var name = candidate?.DisplayName ?? target.ItemId.ToString("D");
        var location = target.LocationId is { } id ? candidate?.Locations.FirstOrDefault(l => l.LocationId == id) : null;
        PlannedItem Skip(OperationIssue issue) => new()
        {
            Seq = seq, ItemId = target.ItemId, LocationId = target.LocationId, DisplayName = name, Action = OperationItemAction.Skip, Issue = issue,
            SourcePath = location?.Path, SourceSourceId = location?.SourceId,
        };

        if (candidate is null || location is null)
        {
            return Skip(OperationIssue.SourceMissing);
        }

        if (location.Kind != StorageKind.Referenced || location.Path is null)
        {
            // Vault blobs are removed only by the vault's own trash and retention rules, never by a file operation.
            return Skip(OperationIssue.NotReferenced);
        }

        if (location.SourceId is { } sid && (!ctx.Sources.TryGetValue(sid, out var source) || source.State != SourceState.Available))
        {
            return Skip(OperationIssue.SourceOffline);
        }

        if (IsProtected(location.Path, ctx.VaultRoot))
        {
            return Skip(OperationIssue.ProtectedLocation);
        }

        if (location.Availability != AvailabilityStatus.Available)
        {
            return Skip(location.Availability == AvailabilityStatus.Offline ? OperationIssue.SourceOffline : OperationIssue.SourceMissing);
        }

        if (location.CurrentHash is not { } hash)
        {
            return Skip(OperationIssue.HashNotCurrent);
        }

        if (TryProbe(location.Path, out var facts) is { } probeIssue)
        {
            return Skip(probeIssue);
        }

        if (!facts.Exists)
        {
            return Skip(OperationIssue.SourceMissing);
        }

        if (facts.IsLink || facts.IsDirectory || facts.IsReparsePoint)
        {
            return Skip(OperationIssue.SourceIsLink);
        }

        if (facts.Size != location.SizeBytes || (location.LastWriteUtc is { } lw && facts.LastWriteUtc != lw))
        {
            return Skip(OperationIssue.SourceChanged);
        }

        if (!ctx.Survivors.TryGetValue(hash, out var survivors))
        {
            survivors = await _store.FindSurvivorsAsync(hash, ctx.BatchLocations, cancellationToken).ConfigureAwait(false);
            ctx.Survivors[hash] = survivors;
        }

        // The copy that stays must be outside this plan and reachable now; vault copies are preferred (ArchiveX verifies them itself).
        var keep = survivors.Where(s => s.LocationId != location.LocationId).FirstOrDefault(s => _fs.Probe(s.Path).IsRegularFile);
        if (keep is null)
        {
            return Skip(OperationIssue.LastCopy);
        }

        if (!_fs.CanRecycle(location.Path))
        {
            return Skip(OperationIssue.NoRecycleBin);
        }

        return new PlannedItem
        {
            Seq = seq,
            ItemId = candidate.ItemId,
            LocationId = location.LocationId,
            DisplayName = name,
            Action = OperationItemAction.Recycle,
            SourcePath = location.Path,
            SourceSourceId = location.SourceId,
            SourceSize = facts.Size,
            SourceWriteUtc = facts.LastWriteUtc,
            SourceFileId = facts.FileId,
            SourceVolumeSerial = facts.VolumeSerial,
            KeepPath = keep.Path,
            ExpectedHash = hash,
        };
    }

    private bool IsProtected(string path, string? vaultRoot) => _protection.Classify(path, vaultRoot) != ProtectionKind.None;

    /// <summary>A probe that fails (access denied, device error) is that row's issue, never a failure of the whole plan.</summary>
    private OperationIssue? TryProbe(string path, out FileFacts facts)
    {
        try
        {
            facts = _fs.Probe(path);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            facts = FileFacts.Absent;
            return OperationIssue.AccessDenied;
        }
        catch (IOException)
        {
            facts = FileFacts.Absent;
            return OperationIssue.SourceOffline;
        }
    }

    private async Task<Dictionary<Guid, OperationCandidate>> LoadAsync(IReadOnlyList<OperationTarget> targets, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, OperationCandidate>();
        foreach (var chunk in targets.Select(t => t.ItemId).Distinct().Chunk(CandidateChunk))
        {
            foreach (var c in await _store.LoadCandidatesAsync(chunk, cancellationToken).ConfigureAwait(false))
            {
                result[c.ItemId] = c;
            }
        }

        return result;
    }
}
