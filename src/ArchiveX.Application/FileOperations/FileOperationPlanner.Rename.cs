using System.Globalization;
using ArchiveX.Application.Security;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.FileOperations;

/// <summary>
/// Phase 20 rename engine (ADR-151). A bulk rename is a Phase 19 plan of same-volume renames: every file keeps its folder and gets the
/// name its template gives; the rows are stored, previewed, approved and executed by the same journal and executor as a move, so the
/// recovery, identity and no-overwrite guarantees of FILE_OPERATIONS §3 apply unchanged. Collisions (an existing file or folder, a
/// catalogued path, two rows wanting one name, a cycle of renames) are found here, before anything runs, and each is that row's issue.
/// </summary>
public sealed partial class FileOperationPlanner
{
    private sealed class RenameEntry
    {
        public required int Index { get; init; }

        public required Guid ItemId { get; init; }

        public required string DisplayName { get; init; }

        public CandidateLocation? Location { get; set; }

        public FileFacts Facts { get; set; }

        public OperationIssue Issue { get; set; }

        public bool Related { get; init; }

        public string? NewPath { get; set; }

        public bool Renamed { get; set; }

        public string SourceKey => PathKey.From(Location!.Path!);

        public string? TargetKey => NewPath is null ? null : PathKey.From(NewPath);

        public bool Moves => Issue == OperationIssue.None && NewPath is not null;

        public string FileName => Path.GetFileName(Location!.Path!);

        public string Folder => Path.GetDirectoryName(Location!.Path!)!;
    }

    private async Task<FileOperationPlan> PlanRenameAsync(FileOperationRequest request, CancellationToken cancellationToken)
    {
        if (request.Destination is not null)
        {
            throw new FileOperationPlanException(PlanProblem.UnexpectedDestination, "A rename keeps every file in its folder; it has no destination.");
        }

        var spec = request.Rename ?? throw new FileOperationPlanException(PlanProblem.RenameSpecRequired, "A rename needs a naming template.");
        RenameTemplate template;
        try
        {
            RenameTemplate.ValidateSpec(spec);
            template = RenameTemplate.Parse(spec.Template);
        }
        catch (RenameTemplateException ex)
        {
            throw new FileOperationPlanException(PlanProblem.TemplateInvalid, ex.Message) { Template = ex.Problem };
        }

        var sources = (await _store.ListSourcesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(s => s.Id);
        var volumes = new Dictionary<Guid, VolumeFacts?>();
        var candidates = await LoadAsync(request.Targets, cancellationToken).ConfigureAwait(false);
        var entries = new List<RenameEntry>();
        var seen = new HashSet<Guid>();
        foreach (var target in request.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            candidates.TryGetValue(target.ItemId, out var candidate);
            var entry = ResolveRenameEntry(entries.Count, target, candidate, sources, volumes, related: false);
            if (entry.Location is { } l && !seen.Add(l.LocationId))
            {
                continue; // the same file selected twice
            }

            entries.Add(entry);
        }

        if (spec.KeepRelatedTogether)
        {
            await AddRelatedAsync(entries, seen, sources, volumes, cancellationToken).ConfigureAwait(false);
        }

        if (entries.Count > _options.MaxTargets)
        {
            throw new FileOperationPlanException(PlanProblem.TooManyTargets,
                string.Create(CultureInfo.InvariantCulture, $"At most {_options.MaxTargets:N0} files can be planned at once (related files included)."));
        }

        var media = template.UsesMedia || spec.Order == RenameOrder.Taken
            ? await _store.LoadRenameFactsAsync(entries.Select(e => e.ItemId).Distinct().ToList(), cancellationToken).ConfigureAwait(false)
            : new Dictionary<Guid, RenameMediaFacts>();

        var ordered = OrderForRename(entries, spec.Order, media);
        NameEntries(ordered, template, spec, media);
        await ResolveRenameConflictsAsync(ordered, request.Policy, cancellationToken).ConfigureAwait(false);
        var rows = SequenceRenames(ordered);

        var sourceIds = rows.Where(r => r.Action != OperationItemAction.Skip && r.SourceSourceId is not null).Select(r => r.SourceSourceId!.Value).Distinct().Order().ToList();
        return new FileOperationPlan
        {
            Id = Guid.CreateVersion7(),
            Kind = FileOperationKind.Rename,
            Policy = request.Policy,
            Items = rows,
            CreatedUtc = _clock.UtcNow,
            SourceIds = sourceIds,
        };
    }

    private RenameEntry ResolveRenameEntry(int index, OperationTarget target, OperationCandidate? candidate, Dictionary<Guid, OperationSourceInfo> sources,
        Dictionary<Guid, VolumeFacts?> volumes, bool related)
    {
        var entry = new RenameEntry { Index = index, ItemId = target.ItemId, DisplayName = candidate?.DisplayName ?? target.ItemId.ToString("D"), Related = related };
        if (candidate is null)
        {
            entry.Issue = OperationIssue.SourceMissing;
            return entry;
        }

        if (candidate.Trashed)
        {
            entry.Issue = OperationIssue.ItemTrashed;
            return entry;
        }

        bool Usable(CandidateLocation l) => l.Kind == StorageKind.Referenced && l.Path is not null && l.Availability == AvailabilityStatus.Available
            && l.SourceId is { } sid && sources.TryGetValue(sid, out var s) && s.State == SourceState.Available;
        var location = target.LocationId is { } wanted
            ? candidate.Locations.FirstOrDefault(l => l.LocationId == wanted && Usable(l))
            : candidate.Locations.FirstOrDefault(Usable);
        if (location is null)
        {
            // A vault copy has no name on disk to change; its display name is edited in the catalog (Edit details), not here.
            var referenced = candidate.Locations.Where(l => l.Kind == StorageKind.Referenced && l.SourceId is not null).ToList();
            entry.Issue = referenced.Count == 0 ? OperationIssue.NotReferenced
                : referenced.Any(l => l.Availability == AvailabilityStatus.Offline || (sources.TryGetValue(l.SourceId!.Value, out var s) && s.State != SourceState.Available))
                    ? OperationIssue.SourceOffline : OperationIssue.NoAvailableCopy;
            return entry;
        }

        entry.Location = location;
        var source = sources[location.SourceId!.Value];
        if (!volumes.TryGetValue(source.Id, out var volume))
        {
            volume = _fs.GetVolume(location.Path!);
            volumes[source.Id] = volume;
        }

        if (IsProtected(location.Path!, null))
        {
            entry.Issue = OperationIssue.ProtectedLocation;
            return entry;
        }

        if (source.IsReadOnly == true || volume?.IsReadOnly == true)
        {
            entry.Issue = OperationIssue.ReadOnlyStorage;
            return entry;
        }

        if (TryProbe(location.Path!, out var facts) is { } probeIssue)
        {
            entry.Issue = probeIssue;
            return entry;
        }

        entry.Facts = facts;
        entry.Issue = !facts.Exists ? OperationIssue.SourceMissing
            : facts.IsLink || facts.IsDirectory ? OperationIssue.SourceIsLink
            : facts.IsReparsePoint ? OperationIssue.SourceOffline
            : OperationIssue.None;
        return entry;
    }

    /// <summary>Catalogued files in the same folders with the same name and another extension (RAW + JPEG, sidecars) join the rename.</summary>
    private async Task AddRelatedAsync(List<RenameEntry> entries, HashSet<Guid> seen, Dictionary<Guid, OperationSourceInfo> sources, Dictionary<Guid, VolumeFacts?> volumes,
        CancellationToken cancellationToken)
    {
        var selected = entries.Where(e => e.Location is not null && e.Issue == OperationIssue.None).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var stems = selected.Select(e => StemKey(e.Location!.Path!)).ToHashSet(StringComparer.Ordinal);
        var folders = selected.Select(e => (e.Location!.SourceId!.Value, e.Folder)).DistinctBy(f => (f.Value, PathKey.From(f.Folder))).ToList();
        var related = (await _store.ListFolderEntriesAsync(folders, cancellationToken).ConfigureAwait(false))
            .Where(f => !seen.Contains(f.LocationId) && stems.Contains(StemKey(f.Path))).ToList();
        if (related.Count == 0)
        {
            return;
        }

        var candidates = await LoadAsync(related.Select(r => new OperationTarget(r.ItemId)).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var r in related)
        {
            if (!seen.Add(r.LocationId))
            {
                continue;
            }

            candidates.TryGetValue(r.ItemId, out var candidate);
            entries.Add(ResolveRenameEntry(entries.Count, new OperationTarget(r.ItemId, r.LocationId), candidate, sources, volumes, related: true));
        }
    }

    /// <summary>Folder and name without extension, as NTFS compares them: the key of a group of related files.</summary>
    private static string StemKey(string path) =>
        PathKey.From(Path.GetDirectoryName(path)!) + "|" + Path.GetFileNameWithoutExtension(path).ToUpperInvariant();

    private static List<RenameEntry> OrderForRename(List<RenameEntry> entries, RenameOrder order, IReadOnlyDictionary<Guid, RenameMediaFacts> media)
    {
        // Entries without a usable file keep their place at the start of the list; they are only reported.
        var problems = entries.Where(e => e.Location is null || e.Issue != OperationIssue.None).OrderBy(e => e.Index);
        var valid = entries.Where(e => e.Location is not null && e.Issue == OperationIssue.None);
        var folder = valid.OrderBy(e => PathKey.From(e.Folder), StringComparer.Ordinal);
        IOrderedEnumerable<RenameEntry> sorted = order switch
        {
            RenameOrder.Modified => folder.ThenBy(e => e.Facts.LastWriteUtc),
            RenameOrder.Taken => folder.ThenBy(e => media.TryGetValue(e.ItemId, out var m) && m.TakenLocal is not null ? 0 : 1)
                .ThenBy(e => media.TryGetValue(e.ItemId, out var m) ? m.TakenLocal : null),
            _ => folder,
        };
        return [.. problems, .. sorted.ThenBy(e => Path.GetFileNameWithoutExtension(e.FileName), StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.FileName, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.FileName, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Gives every usable entry its new name. Related files form one group: they share the counter value, and the group's first file
    /// (in rename order) supplies the name, dates and pixel size, so <c>IMG_1.CR2</c> and <c>IMG_1.jpg</c> become <c>X.CR2</c> and <c>X.jpg</c>.
    /// </summary>
    private static void NameEntries(List<RenameEntry> ordered, RenameTemplate template, RenameSpec spec, IReadOnlyDictionary<Guid, RenameMediaFacts> media)
    {
        var groups = new Dictionary<string, (RenameEntry Primary, long Counter)>(StringComparer.Ordinal);
        long next = spec.CounterStart;
        foreach (var e in ordered.Where(e => e.Location is not null && e.Issue == OperationIssue.None))
        {
            var key = spec.KeepRelatedTogether ? StemKey(e.Location!.Path!) : e.Location!.LocationId.ToString("N");
            if (!groups.TryGetValue(key, out var group))
            {
                group = (e, next);
                groups[key] = group;
                next += spec.CounterStep;
            }

            var primary = group.Primary;
            media.TryGetValue(primary.ItemId, out var facts);
            var input = new RenameInput(Path.GetFileNameWithoutExtension(primary.FileName) + Path.GetExtension(e.FileName), Path.GetFileName(e.Folder) ?? string.Empty,
                primary.Facts.LastWriteUtc, facts?.TakenLocal, facts?.Width, facts?.Height, group.Counter);
            var name = template.Apply(spec, input);
            if (name is null)
            {
                e.Issue = OperationIssue.TokenUnavailable;
                continue;
            }

            if (string.Equals(name, e.FileName, StringComparison.Ordinal))
            {
                e.Issue = OperationIssue.NameUnchanged;
                continue;
            }

            if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)))
            {
                e.Issue = OperationIssue.InvalidName; // nothing left of the name but its extension
                continue;
            }

            if (name.Length > PathPolicy.MaxComponentLength)
            {
                e.Issue = OperationIssue.PathTooLong;
                continue;
            }

            if (!PathPolicy.IsSafeName(name))
            {
                e.Issue = OperationIssue.InvalidName;
                continue;
            }

            // Check #2 (CHECK2-023): a rename never turns a file into a program, script or shortcut type it was not (README → README.cmd).
            // Keeping an existing extension of that kind, or changing between two such types, is not this rule's business.
            var oldExtension = Path.GetExtension(e.FileName);
            var newExtension = Path.GetExtension(name);
            if (!string.Equals(oldExtension, newExtension, StringComparison.OrdinalIgnoreCase)
                && LaunchPolicy.IsBlockedExtension(newExtension) && !LaunchPolicy.IsBlockedExtension(oldExtension))
            {
                e.Issue = OperationIssue.ExecutableExtension;
                continue;
            }

            var path = Path.Combine(e.Folder, name);
            var check = PathPolicy.Check(path);
            if (!check.IsValid)
            {
                e.Issue = check.Problem == PathProblem.TooLong ? OperationIssue.PathTooLong : OperationIssue.InvalidName;
                continue;
            }

            e.NewPath = path;
        }
    }

    /// <summary>
    /// Finds every collision before execution. A target name is free when nothing is there on disk or in the catalog, no earlier row
    /// wants it, or the file there is itself renamed away by this plan (a chain, ordered by <see cref="SequenceRenames"/>). Files in a
    /// cycle of renames are skipped (<see cref="OperationIssue.RenameCycle"/>): breaking a cycle would need a temporary name, and a crash
    /// in between would leave a file under a name the user never saw.
    /// </summary>
    private async Task ResolveRenameConflictsAsync(List<RenameEntry> ordered, ConflictPolicy policy, CancellationToken cancellationToken)
    {
        var catalogued = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in ordered.Where(e => e.Moves).Select(e => e.TargetKey!).Distinct(StringComparer.Ordinal).Chunk(CandidateChunk))
        {
            catalogued.UnionWith(await _store.FindCataloguedPathKeysAsync(chunk, cancellationToken).ConfigureAwait(false));
        }

        // The sources that will be renamed away (tentatively: a mover that is skipped later releases nothing, see below).
        var movers = ordered.Where(e => e.Moves).ToDictionary(e => e.SourceKey, StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in ordered.Where(e => e.Moves))
        {
            var key = e.TargetKey!;
            var caseOnly = key == e.SourceKey;
            bool Free(string k, string path, bool allowChain) =>
                !taken.Contains(k)
                && (caseOnly && k == e.SourceKey
                    || (allowChain && movers.TryGetValue(k, out var other) && other != e)
                    || (!_fs.Probe(path).Exists && !catalogued.Contains(k)));
            if (Free(key, e.NewPath!, allowChain: true))
            {
                taken.Add(key);
                continue;
            }

            var conflict = taken.Contains(key) ? OperationIssue.DuplicateTargetInBatch : OperationIssue.DestinationExists;
            if (policy == ConflictPolicy.Skip)
            {
                e.Issue = conflict;
                continue;
            }

            // Keep both: the next free "name (n).ext"; never a name another row of the plan vacates (no chains into numbered names).
            var stem = Path.GetFileNameWithoutExtension(e.NewPath!);
            var extension = Path.GetExtension(e.NewPath!);
            string? chosen = null;
            for (var n = 2; n <= MaxKeepBothAttempts && chosen is null; n++)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"{stem} ({n}){extension}");
                var path = Path.Combine(e.Folder, name);
                if (name.Length > PathPolicy.MaxComponentLength || !PathPolicy.IsSafeName(name) || !PathPolicy.Check(path).IsValid)
                {
                    break;
                }

                var k = PathKey.From(path);
                if (taken.Contains(k) || movers.ContainsKey(k) || _fs.Probe(path).Exists
                    || (await _store.FindCataloguedPathKeysAsync([k], cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    continue;
                }

                chosen = path;
            }

            if (chosen is null)
            {
                e.Issue = conflict;
                continue;
            }

            e.NewPath = chosen;
            e.Renamed = true;
            taken.Add(PathKey.From(chosen));
        }

        // A row whose target is the old name of a row that does not run (skipped, or part of a cycle) collides with that file.
        while (true)
        {
            var changed = false;
            var running = ordered.Where(e => e.Moves).ToDictionary(e => e.SourceKey, StringComparer.Ordinal);
            foreach (var e in ordered.Where(e => e.Moves))
            {
                var key = e.TargetKey!;
                if (key != e.SourceKey && !running.ContainsKey(key) && movers.ContainsKey(key))
                {
                    e.Issue = OperationIssue.DestinationExists;
                    changed = true;
                }
            }

            if (!changed && MarkCycles(ordered) == 0)
            {
                return;
            }
        }
    }

    /// <summary>Marks rows that are part of a cycle (A → B's name, B → A's name, …). Returns how many were marked.</summary>
    private static int MarkCycles(List<RenameEntry> ordered)
    {
        var bySource = ordered.Where(e => e.Moves).ToDictionary(e => e.SourceKey, StringComparer.Ordinal);
        var marked = 0;
        var done = new HashSet<RenameEntry>();
        foreach (var start in bySource.Values)
        {
            var path = new List<RenameEntry>();
            var onPath = new HashSet<RenameEntry>();
            var current = start;
            while (current is not null && !done.Contains(current))
            {
                if (!onPath.Add(current))
                {
                    // current is where the cycle begins on this path.
                    foreach (var e in path.SkipWhile(e => e != current))
                    {
                        e.Issue = OperationIssue.RenameCycle;
                        marked++;
                    }

                    break;
                }

                path.Add(current);
                var key = current.TargetKey!;
                current = key != current.SourceKey && bySource.TryGetValue(key, out var next) ? next : null;
            }

            done.UnionWith(path);
        }

        return marked;
    }

    /// <summary>
    /// The rows in execution order: reported problems first, then renames with every row after the row that vacates its target name
    /// (stable: otherwise in rename order).
    /// </summary>
    private static List<PlannedItem> SequenceRenames(List<RenameEntry> ordered)
    {
        var bySource = ordered.Where(e => e.Moves).ToDictionary(e => e.SourceKey, StringComparer.Ordinal);
        var emitted = new HashSet<RenameEntry>();
        var sequence = new List<RenameEntry>();
        void Emit(RenameEntry e)
        {
            // Depth is bounded: cycles were removed, so each dependency chain ends.
            var chain = new Stack<RenameEntry>();
            var current = e;
            while (current is not null && !emitted.Contains(current))
            {
                chain.Push(current);
                var key = current.TargetKey!;
                current = key != current.SourceKey && bySource.TryGetValue(key, out var vacating) ? vacating : null;
            }

            while (chain.Count > 0)
            {
                var next = chain.Pop();
                emitted.Add(next);
                sequence.Add(next);
            }
        }

        var rows = new List<PlannedItem>(ordered.Count);
        var seq = 0;
        foreach (var e in ordered.Where(e => !e.Moves))
        {
            rows.Add(new PlannedItem
            {
                Seq = seq++, ItemId = e.ItemId, LocationId = e.Location?.LocationId, DisplayName = e.DisplayName, Action = OperationItemAction.Skip, Issue = e.Issue,
                SourcePath = e.Location?.Path, SourceSourceId = e.Location?.SourceId, DestinationPath = e.NewPath, Related = e.Related,
            });
        }

        foreach (var e in ordered.Where(e => e.Moves))
        {
            Emit(e);
        }

        foreach (var e in sequence)
        {
            rows.Add(new PlannedItem
            {
                Seq = seq++,
                ItemId = e.ItemId,
                LocationId = e.Location!.LocationId,
                DisplayName = e.DisplayName,
                Action = OperationItemAction.Rename,
                Renamed = e.Renamed,
                SourcePath = e.Location.Path,
                SourceSourceId = e.Location.SourceId,
                DestinationSourceId = e.Location.SourceId,
                SourceSize = e.Facts.Size,
                SourceWriteUtc = e.Facts.LastWriteUtc,
                SourceFileId = e.Facts.FileId,
                SourceVolumeSerial = e.Facts.VolumeSerial,
                DestinationPath = e.NewPath,
                Related = e.Related,
            });
        }

        return rows;
    }
}
