using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.FileOperations;

/// <summary>
/// Phase 20 undo (ADR-152). Undo is a new file operation, not a restoration of old database values: it plans one same-volume rename
/// back per reversible row of a finished operation, and only for a file that is provably the one the operation put there and that
/// nobody changed since — same file id, size and last-write time as recorded, still catalogued at that path, with its old name free.
/// Anything else is a row with an issue (shown in the preview, never forced). Rows that changed the disk without a reversal path
/// (copies, Recycle Bin removals, cross-volume moves) are listed as "cannot be undone". The plan is previewed and approved like any
/// other, and the executor re-checks every fact again before it renames.
/// </summary>
public sealed partial class FileOperationPlanner
{
    private const int UndoPage = 2000;

    private async Task<FileOperationPlan> PlanUndoAsync(FileOperationRequest request, CancellationToken cancellationToken)
    {
        if (request.Destination is not null || request.Rename is not null || request.Targets is { Count: > 0 })
        {
            throw new FileOperationPlanException(PlanProblem.UnexpectedDestination, "An undo takes only the operation it reverses.");
        }

        var originalId = request.UndoOf ?? throw new FileOperationPlanException(PlanProblem.OperationNotFound, "Choose the operation to undo.");
        var original = await _store.GetAsync(originalId, cancellationToken).ConfigureAwait(false)
            ?? throw new FileOperationPlanException(PlanProblem.OperationNotFound, "The operation no longer exists.");
        if (original.State != FileOperationState.Finished)
        {
            throw new FileOperationPlanException(PlanProblem.OperationNotFinished, "Only a finished operation can be undone; an unfinished one can be resumed or rolled back.");
        }

        if (OperationCommands.ReversibilityOf(original.Kind) == Reversibility.NotReversible)
        {
            throw new FileOperationPlanException(PlanProblem.NotUndoable, "This kind of operation cannot be undone in ArchiveX.");
        }

        if (original.ReversedById is not null && original.ReversedByState != FileOperationState.Planned)
        {
            throw new FileOperationPlanException(PlanProblem.AlreadyUndone, "This operation was already undone (or its undo is running).");
        }

        var sources = (await _store.ListSourcesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(s => s.Id);
        var originalRows = new List<OperationItemRecord>();
        var after = -1;
        while (true)
        {
            var page = await _store.GetItemsAsync(originalId, after, UndoPage, unfinishedOnly: false, cancellationToken).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            originalRows.AddRange(page);
            after = page[^1].Seq;
        }

        var reversible = originalRows.Where(r => OperationCommands.IsReversible(original.Kind, r.Action, r.Outcome)).ToList();
        var catalogPaths = new Dictionary<Guid, string>();
        foreach (var chunk in reversible.Where(r => r.LocationId is not null).Select(r => r.LocationId!.Value).Chunk(CandidateChunk))
        {
            foreach (var (id, path) in await _store.GetLocationPathsAsync(chunk, cancellationToken).ConfigureAwait(false))
            {
                catalogPaths[id] = path;
            }
        }

        var oldKeys = reversible.Where(r => r.SourcePath is not null).Select(r => PathKey.From(r.SourcePath!)).Distinct(StringComparer.Ordinal).ToList();
        var cataloguedOld = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in oldKeys.Chunk(CandidateChunk))
        {
            cataloguedOld.UnionWith(await _store.FindCataloguedPathKeysAsync(chunk, cancellationToken).ConfigureAwait(false));
        }

        var vaultRoot = await _store.GetVaultRootAsync(cancellationToken).ConfigureAwait(false);
        var plans = new Dictionary<Guid, ArchiveX.Application.Sources.ExclusionPlan>();
        var excludedOld = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // folders a reversal would put a file back into
        var seenOld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in reversible)
        {
            if (r.SourcePath is { } back && Path.GetDirectoryName(back) is { } folder && seenOld.Add(folder)
                && r.SourceSourceId is { } sid && sources.TryGetValue(sid, out var source)
                && await IsExcludedAsync(plans, source, folder, vaultRoot, cancellationToken).ConfigureAwait(false))
            {
                excludedOld.Add(folder);
            }
        }

        var rows = new List<PlannedItem>();
        var seq = 0;
        // Rows that cannot be undone are listed first, then the reversals in the opposite order of the original (a chain of renames
        // is undone from its end, so every file's old name is free when its turn comes).
        foreach (var r in originalRows.Where(r => OperationCommands.IsIrreversibleChange(original.Kind, r.Action, r.Outcome)))
        {
            rows.Add(new PlannedItem
            {
                Seq = seq++, ItemId = r.ItemId, LocationId = r.LocationId, DisplayName = r.DisplayName, Action = OperationItemAction.Skip,
                Issue = OperationIssue.NotUndoable, SourcePath = r.DestinationPath, DestinationPath = r.SourcePath, SourceSourceId = DestinationSourceOf(original, r),
            });
        }

        var reversals = new List<PlannedItem>();
        var vacated = new HashSet<string>(StringComparer.Ordinal); // names an earlier reversal of this plan renames away
        foreach (var r in reversible.OrderByDescending(r => r.Seq))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reversal = PlanReversal(original, r, sources, catalogPaths, cataloguedOld, vacated, excludedOld);
            if (reversal.Action != OperationItemAction.Skip)
            {
                vacated.Add(PathKey.From(reversal.SourcePath!));
            }

            reversals.Add(reversal);
        }

        foreach (var row in reversals.Where(x => x.Action == OperationItemAction.Skip).Concat(reversals.Where(x => x.Action != OperationItemAction.Skip)))
        {
            rows.Add(row with { Seq = seq++ });
        }

        var sourceIds = rows.Where(r => r.Action != OperationItemAction.Skip)
            .SelectMany(r => new[] { r.SourceSourceId, r.DestinationSourceId }).Where(s => s is not null).Select(s => s!.Value).Distinct().Order().ToList();
        return new FileOperationPlan
        {
            Id = Guid.CreateVersion7(),
            Kind = FileOperationKind.Undo,
            Policy = ConflictPolicy.Skip, // an undo never picks another name: the point is the old one
            Items = rows,
            CreatedUtc = _clock.UtcNow,
            SourceIds = sourceIds,
            ReversesOperationId = originalId,
            ReversesKind = original.Kind,
        };
    }

    private static Guid? DestinationSourceOf(FileOperationRecord op, OperationItemRecord row) => row.DestinationSourceId ?? op.DestinationSourceId;

    private PlannedItem PlanReversal(FileOperationRecord original, OperationItemRecord r, Dictionary<Guid, OperationSourceInfo> sources,
        Dictionary<Guid, string> catalogPaths, HashSet<string> cataloguedOld, HashSet<string> vacated, HashSet<string> excludedOld)
    {
        var current = r.DestinationPath!; // where the operation put the file
        var old = r.SourcePath!;           // where it was
        var currentSource = DestinationSourceOf(original, r);
        PlannedItem Skip(OperationIssue issue) => new()
        {
            Seq = 0, ItemId = r.ItemId, LocationId = r.LocationId, DisplayName = r.DisplayName, Action = OperationItemAction.Skip, Issue = issue,
            SourcePath = current, DestinationPath = old, SourceSourceId = currentSource, DestinationSourceId = r.SourceSourceId,
        };

        bool Available(Guid? id) => id is { } s && sources.TryGetValue(s, out var info) && info.State == SourceState.Available;
        if (!Available(currentSource) || !Available(r.SourceSourceId))
        {
            return Skip(sources.TryGetValue(currentSource ?? Guid.Empty, out var a) && a.State == SourceState.Removed ? OperationIssue.NotReferenced : OperationIssue.SourceOffline);
        }

        if (sources[r.SourceSourceId!.Value].IsReadOnly == true || sources[currentSource!.Value].IsReadOnly == true)
        {
            return Skip(OperationIssue.ReadOnlyStorage);
        }

        if (IsProtected(current, null) || IsProtected(old, null) || excludedOld.Contains(Path.GetDirectoryName(old) ?? old))
        {
            return Skip(OperationIssue.ProtectedLocation);
        }

        if (TryProbe(current, out var facts) is { } probeIssue)
        {
            return Skip(probeIssue);
        }

        if (!facts.Exists)
        {
            var root = Path.GetPathRoot(current);
            return Skip(root is not null && _fs.Probe(root).Exists ? OperationIssue.ChangedSinceOperation : OperationIssue.SourceOffline);
        }

        if (facts.IsLink || facts.IsDirectory || facts.IsReparsePoint)
        {
            return Skip(OperationIssue.ChangedSinceOperation);
        }

        // The file the operation moved (its id, recorded when the rename was prepared) with the size and write time it had then. A file
        // edited, replaced or swapped since is newer work; reversing would rename it on the strength of old facts.
        var recordedId = r.DestinationFileId ?? r.SourceFileId;
        if ((recordedId is not null && facts.FileId is not null && !string.Equals(recordedId, facts.FileId, StringComparison.Ordinal))
            || facts.Size != r.SourceSize || facts.LastWriteUtc != r.SourceWriteUtc)
        {
            return Skip(OperationIssue.ChangedSinceOperation);
        }

        // The catalog must still have this file at the place the operation recorded (the reversal updates that same location).
        if (r.LocationId is not { } location || !catalogPaths.TryGetValue(location, out var catalogued)
            || !string.Equals(PathKey.From(catalogued), PathKey.From(current), StringComparison.Ordinal))
        {
            return Skip(OperationIssue.ChangedSinceOperation);
        }

        var caseOnly = string.Equals(PathKey.From(current), PathKey.From(old), StringComparison.Ordinal);
        if (!caseOnly && !vacated.Contains(PathKey.From(old)))
        {
            var oldFacts = _fs.Probe(old);
            if (oldFacts.Exists || cataloguedOld.Contains(PathKey.From(old)))
            {
                return Skip(OperationIssue.DestinationExists); // never overwrite what took the old name since
            }
        }

        var folder = _fs.Probe(Path.GetDirectoryName(old)!);
        if (!folder.Exists || !folder.IsDirectory || (folder.IsReparsePoint && Path.GetPathRoot(old) != Path.GetDirectoryName(old)))
        {
            return Skip(OperationIssue.DestinationUnavailable);
        }

        return new PlannedItem
        {
            Seq = 0,
            ItemId = r.ItemId,
            LocationId = r.LocationId,
            DisplayName = r.DisplayName,
            Action = OperationItemAction.Rename,
            SourcePath = current,
            SourceSourceId = currentSource,
            DestinationSourceId = r.SourceSourceId,
            SourceSize = facts.Size,
            SourceWriteUtc = facts.LastWriteUtc,
            SourceFileId = facts.FileId,
            SourceVolumeSerial = facts.VolumeSerial,
            DestinationPath = old,
        };
    }
}
