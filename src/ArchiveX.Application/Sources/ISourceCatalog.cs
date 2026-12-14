using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Sources;

/// <summary>A catalogued file location belonging to a source.</summary>
public sealed record KnownLocation(
    Guid LocationId,
    Guid ItemId,
    string Path,
    long SizeBytes,
    DateTimeOffset? LastWriteUtc,
    AvailabilityStatus Availability)
{
    /// <summary>Phase 15: file ID recorded by an earlier scan (local NTFS only), or null.</summary>
    public string? FileId { get; init; }

    /// <summary>Serial of the volume the file ID belongs to.</summary>
    public long? VolumeSerial { get; init; }
}

/// <summary>A regular file found on disk by a scan.</summary>
public sealed record ScannedFile(string Path, long SizeBytes, DateTimeOffset LastWriteUtc)
{
    /// <summary>Phase 15: the file's ID on its volume (16 hex digits) when the file system provides stable IDs (ADR-110).</summary>
    public string? FileId { get; init; }
}

public sealed record LocationUpdate(Guid LocationId, ScannedFile File);

public sealed record LocationStatus(Guid LocationId, AvailabilityStatus Status);

/// <summary>Phase 15: a file ID learned for a known, unchanged location (filled once, then kept current).</summary>
public sealed record LocationFileId(Guid LocationId, string FileId);

/// <summary>Changes from one part of a scan, applied atomically.</summary>
public sealed record ScanBatch
{
    public IReadOnlyList<ScannedFile> NewFiles { get; init; } = [];

    /// <summary>Same path, different size or modification time.</summary>
    public IReadOnlyList<LocationUpdate> Changed { get; init; } = [];

    /// <summary>Same file found at a new path (rename or move inside the source).</summary>
    public IReadOnlyList<LocationUpdate> Moved { get; init; } = [];

    /// <summary>Unchanged files: only the "seen in this scan" marker is updated.</summary>
    public IReadOnlyList<Guid> Seen { get; init; } = [];

    public IReadOnlyList<LocationStatus> StatusChanges { get; init; } = [];

    public IReadOnlyList<LocationFileId> FileIds { get; init; } = [];

    public int Count => NewFiles.Count + Changed.Count + Moved.Count + Seen.Count + StatusChanges.Count + FileIds.Count;
}

/// <summary>
/// One scan of one source. Phase 15 adds what the scan needs to stay safe on multi-storage setups: the recorded identity it must
/// find before it changes anything, the volume serial written with file IDs, and whether the scan resumes an earlier one.
/// </summary>
public sealed record ScanSession(Guid SourceId, string RootPath, long ScanNumber, IReadOnlyList<string> Exclusions, bool HadLocations)
{
    public StorageIdentity Identity { get; init; } = StorageIdentity.None;

    /// <summary>Set while catalogued paths still name the old root of a relocated source (they are rewritten first).</summary>
    public string? RelocatingFrom { get; init; }

    /// <summary>True when this session continues a paused or interrupted scan (same scan number).</summary>
    public bool Resumed { get; init; }

    public SourceState State { get; init; }

    /// <summary>ADR-165: what this folder leaves out.</summary>
    public ExclusionSettings Settings { get; init; } = ExclusionSettings.None;

    /// <summary>
    /// Check #2 (CHECK2-004): path keys of files held by an approved file operation that has started and not finished (its source or
    /// destination). The scan does not catalogue a new file at such a path: Resume or Roll back reconciles it into the original item,
    /// so the item's tags and collections stay attached to the file.
    /// </summary>
    public IReadOnlySet<string> ReservedPathKeys { get; init; } = EmptyKeys;

    private static readonly IReadOnlySet<string> EmptyKeys = new HashSet<string>(StringComparer.Ordinal);
}

public sealed record ScanBatchResult(int Added, int Skipped);

/// <summary>
/// Persistence operations used by the folder scanner. Designed so a scan never needs the whole
/// catalog in memory: known files are looked up per directory, and files not seen in the current
/// scan are found through a scan number stored on each location.
/// </summary>
public interface ISourceCatalog
{
    /// <summary>ADR-165: marks the catalogued files that are in excluded folders and moves items accordingly.</summary>
    Task RefreshExclusionsAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>False once the exclusions changed (or a newer scan began): the scan must start over and may mark nothing.</summary>
    Task<bool> IsScanCurrentAsync(Guid sourceId, long scanNumber, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a scan: increments and returns the source's scan number — unless <paramref name="resumeScanNumber"/> is still the
    /// source's current number (a paused or interrupted scan continues; nothing it committed is redone).
    /// </summary>
    Task<ScanSession> BeginScanAsync(Guid sourceId, long? resumeScanNumber = null, CancellationToken cancellationToken = default);

    /// <summary>Known locations of the source whose parent directory is <paramref name="directory"/>.</summary>
    Task<IReadOnlyList<KnownLocation>> GetKnownInDirectoryAsync(Guid sourceId, string directory, CancellationToken cancellationToken = default);

    Task<ScanBatchResult> ApplyScanBatchAsync(ScanSession session, ScanBatch batch, CancellationToken cancellationToken = default);

    /// <summary>Locations of the source that were not seen in the given scan, in id order.</summary>
    Task<IReadOnlyList<KnownLocation>> GetUnseenAsync(ScanSession session, Guid? afterLocationId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Sets the availability of every non-deleted location of the source (offline drive, missing root).</summary>
    Task<int> MarkAllAsync(Guid sourceId, AvailabilityStatus status, CancellationToken cancellationToken = default);

    Task CompleteScanAsync(Guid sourceId, AvailabilityStatus availability, DateTimeOffset? scannedUtc, CancellationToken cancellationToken = default);
}
