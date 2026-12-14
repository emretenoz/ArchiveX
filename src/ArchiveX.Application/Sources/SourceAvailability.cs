using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Sources;

/// <summary>What one check decided for a source (pure result of <see cref="SourceStateRules.Evaluate"/>).</summary>
public sealed record SourceCheck
{
    public required SourceState State { get; init; }

    /// <summary>Availability to give the source's locations, or null to leave them as they are.</summary>
    public AvailabilityStatus? LocationAvailability { get; init; }

    /// <summary>Identity to record (adopted for sources registered before Phase 15, refreshed when verified); null keeps the recorded one.</summary>
    public StorageIdentity? Identity { get; init; }

    public StorageFacts Facts { get; init; } = new();

    public IdentityMatch Match { get; init; }

    public string? Detail { get; init; }

    /// <summary>Path where the storage (or a look-alike to confirm) was found.</summary>
    public string? CandidatePath { get; init; }

    /// <summary>The folder can be scanned now (reachable and verified or adopted).</summary>
    public bool CanScan => State == SourceState.Available;
}

/// <summary>Result of recording a check: what the state was before.</summary>
public sealed record SourceStateChange(Guid SourceId, SourceState Previous, SourceState Current, long LocationsChanged)
{
    public bool Changed => Previous != Current;
}

/// <summary>
/// The availability model (Phase 15, ADR-108). Pure rules, unit tested: a check result is turned into a source state and the
/// availability its locations get. No rule ever produces <see cref="AvailabilityStatus.Deleted"/>; an unreachable or unverified
/// storage makes files Offline (or Inaccessible), never Missing — Missing is only used when the registered volume itself answers
/// and the folder is not on it.
/// </summary>
public static class SourceStateRules
{
    public static SourceCheck Evaluate(Source source, StorageProbe probe)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(probe);
        var recorded = source.Identity;
        switch (probe.Reachability)
        {
            case StorageReachability.Reachable:
                var match = StorageIdentities.Compare(recorded, probe.Identity);
                return match switch
                {
                    IdentityMatch.NotRecorded or IdentityMatch.Verified => new SourceCheck
                    {
                        State = SourceState.Available,
                        Identity = Merge(recorded, probe.Identity),
                        Facts = probe.Facts,
                        Match = match,
                    },
                    _ => new SourceCheck
                    {
                        // Something else answers at the registered path. Our files are not reachable: Offline, and nothing is
                        // scanned (a scan would mark every file missing and catalogue the other device's files as new items).
                        State = SourceState.IdentityMismatch,
                        LocationAvailability = AvailabilityStatus.Offline,
                        Facts = probe.Facts,
                        Match = match,
                        Detail = match == IdentityMatch.Different ? "different-volume" : match == IdentityMatch.Uncertain ? "different-folder" : "identity-unreadable",
                        CandidatePath = source.RootPath,
                    },
                };

            case StorageReachability.FolderMissing:
                if (recorded.VolumeSerial is { } serial && probe.VolumeSerialOfMissingFolder is { } other && !StorageIdentities.SameSerial(serial, other))
                {
                    // The drive letter now belongs to another volume: our drive is simply not connected.
                    return new SourceCheck
                    {
                        State = SourceState.Offline,
                        LocationAvailability = AvailabilityStatus.Offline,
                        Facts = probe.Facts,
                        Detail = "other-volume",
                    };
                }

                return new SourceCheck
                {
                    State = SourceState.FolderMissing,
                    LocationAvailability = AvailabilityStatus.Missing,
                    Facts = probe.Facts,
                    Detail = probe.Detail,
                };

            case StorageReachability.AccessDenied:
                return new SourceCheck
                {
                    State = SourceState.AccessDenied,
                    LocationAvailability = AvailabilityStatus.Inaccessible,
                    Facts = probe.Facts,
                    Detail = probe.Detail,
                };

            case StorageReachability.VolumeAbsent:
                return new SourceCheck
                {
                    State = SourceState.Offline,
                    LocationAvailability = AvailabilityStatus.Offline,
                    Facts = probe.Facts,
                    Detail = probe.Detail,
                };

            default: // Unreachable, TimedOut
                return new SourceCheck
                {
                    State = SourceState.Unreachable,
                    LocationAvailability = AvailabilityStatus.Offline,
                    Facts = probe.Facts,
                    Detail = probe.Detail,
                };
        }
    }

    /// <summary>
    /// Location states a source's files may be lifted from when its storage is confirmed available again: only the ones a
    /// source-level problem caused. Missing files stay Missing until a scan sees them.
    /// </summary>
    public static IReadOnlyList<AvailabilityStatus> RestorableOnReconnect(SourceState previous) => previous switch
    {
        SourceState.AccessDenied => [AvailabilityStatus.Inaccessible, AvailabilityStatus.Offline],
        _ => [AvailabilityStatus.Offline],
    };

    /// <summary>
    /// Keeps the recorded serial and folder ID (they define the source) and refreshes what may legitimately change: the volume
    /// GUID (another PC), file system name and resolved path. A source without a record adopts everything observed.
    /// </summary>
    public static StorageIdentity Merge(StorageIdentity recorded, StorageIdentity observed)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(observed);
        if (recorded.IsEmpty)
        {
            return observed;
        }

        return recorded with
        {
            VolumeSerial = recorded.VolumeSerial is { } r && observed.VolumeSerial is { } o && o > r ? o : recorded.VolumeSerial ?? observed.VolumeSerial,
            RootFileId = recorded.RootFileId ?? observed.RootFileId,
            VolumeGuid = observed.VolumeGuid ?? recorded.VolumeGuid,
            FileSystem = observed.FileSystem ?? recorded.FileSystem,
            ResolvedKey = observed.ResolvedKey ?? recorded.ResolvedKey,
        };
    }

    /// <summary>
    /// The folder's path below its volume root (<c>Photos\2024</c> for <c>E:\Photos\2024</c> mounted at <c>E:\</c>); null when the root
    /// path is not below the mount point. Used to look for the same folder on the same volume under another letter.
    /// </summary>
    public static string? RelativeToMount(string rootPath, string? mountPoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var mount = string.IsNullOrEmpty(mountPoint) ? Path.GetPathRoot(rootPath) : mountPoint;
        if (string.IsNullOrEmpty(mount))
        {
            return null;
        }

        var rootKey = PathKey.From(rootPath);
        var mountKey = PathKey.From(mount);
        var prefix = mountKey.EndsWith('\\') ? mountKey : mountKey + "\\";
        if (string.Equals(rootKey, mountKey, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (!rootKey.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        return trimmed.Length > prefix.Length ? trimmed[prefix.Length..] : string.Empty;
    }
}

/// <summary>Persistence of source states (Phase 15, implemented in Infrastructure).</summary>
public interface ISourceStateStore
{
    /// <summary>
    /// Records a check: state, facts, identity and candidate; changes the source's location availability (in short batches) when
    /// the check says so; records an activity entry only when the state changed (no repeated notifications).
    /// </summary>
    Task<SourceStateChange> RecordCheckAsync(Guid sourceId, SourceCheck check, DateTimeOffset checkedUtc, CancellationToken cancellationToken = default);

    /// <summary>Gives the source's locations in <paramref name="fromStates"/> the availability <paramref name="target"/>, in batches.</summary>
    Task<long> SetLocationAvailabilityAsync(Guid sourceId, IReadOnlyCollection<AvailabilityStatus> fromStates, AvailabilityStatus target, CancellationToken cancellationToken = default);

    /// <summary>
    /// Points the source at a new root (drive-letter change, moved storage): rewrites the root, records the old one for the path
    /// rewrite the next scan performs, adopts <paramref name="identity"/> and records who decided. Refuses overlaps.
    /// </summary>
    Task BeginRelocationAsync(Guid sourceId, string newRoot, StorageIdentity identity, string? mountPoint, bool automatic, CancellationToken cancellationToken = default);

    /// <summary>Rewrites up to <paramref name="limit"/> catalogued paths of a relocating source; 0 when finished (the marker is then cleared).</summary>
    Task<int> RelocateBatchAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Starts removing a folder that still has catalogued files: the source becomes Removed (no checks, no scans).</summary>
    Task BeginRemovalAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check #2 final re-audit (RA-01): brings a removed source back as a listed folder (state Unknown until the next check) together
    /// with exactly the items its removal trashed (ids, tags, collections unchanged). Refuses when a listed folder now overlaps it.
    /// Returns the number of items brought back (0 when the source was not removed).
    /// </summary>
    Task<int> ReviveRemovedAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Safety re-audit SR-03: brings a removed source back <em>at a new root</em> in one transaction — the relocation's checks (ArchiveX
    /// data, the vault, other folders) run first, and a refusal changes nothing (the folder stays removed, its items in Trash).
    /// Returns the number of items brought back.
    /// </summary>
    Task<int> ReattachRemovedAsync(Guid sourceId, string newRoot, StorageIdentity identity, string? mountPoint, CancellationToken cancellationToken = default);

    /// <summary>Moves up to <paramref name="limit"/> items whose only copies are in the removed source to Trash; 0 when finished.</summary>
    Task<int> RemoveBatchAsync(Guid sourceId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Counts of items that would go to Trash vs. keep another copy when the source is removed.</summary>
    Task<SourceRemovalPreview> PreviewRemovalAsync(Guid sourceId, CancellationToken cancellationToken = default);
}

public sealed record SourceRemovalPreview(long ItemsToTrash, long ItemsWithOtherCopies, long AlreadyTrashed);
