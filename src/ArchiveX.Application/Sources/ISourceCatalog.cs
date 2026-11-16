using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Sources;

/// <summary>A catalogued file location belonging to a source.</summary>
public sealed record KnownLocation(
    Guid LocationId,
    Guid ItemId,
    string Path,
    long SizeBytes,
    DateTimeOffset? LastWriteUtc,
    AvailabilityStatus Availability);

/// <summary>A regular file found on disk by a scan.</summary>
public sealed record ScannedFile(string Path, long SizeBytes, DateTimeOffset LastWriteUtc);

public sealed record LocationUpdate(Guid LocationId, ScannedFile File);

public sealed record LocationStatus(Guid LocationId, AvailabilityStatus Status);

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

    public int Count => NewFiles.Count + Changed.Count + Moved.Count + Seen.Count + StatusChanges.Count;
}

public sealed record ScanSession(Guid SourceId, string RootPath, long ScanNumber, IReadOnlyList<string> Exclusions, bool HadLocations);

public sealed record ScanBatchResult(int Added, int Skipped);

/// <summary>
/// Persistence operations used by the folder scanner. Designed so a scan never needs the whole
/// catalog in memory: known files are looked up per directory, and files not seen in the current
/// scan are found through a scan number stored on each location.
/// </summary>
public interface ISourceCatalog
{
    /// <summary>Starts a scan: increments and returns the source's scan number.</summary>
    Task<ScanSession> BeginScanAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>Known locations of the source whose parent directory is <paramref name="directory"/>.</summary>
    Task<IReadOnlyList<KnownLocation>> GetKnownInDirectoryAsync(Guid sourceId, string directory, CancellationToken cancellationToken = default);

    Task<ScanBatchResult> ApplyScanBatchAsync(ScanSession session, ScanBatch batch, CancellationToken cancellationToken = default);

    /// <summary>Locations of the source that were not seen in the given scan, in id order.</summary>
    Task<IReadOnlyList<KnownLocation>> GetUnseenAsync(ScanSession session, Guid? afterLocationId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Sets the availability of every non-deleted location of the source (offline drive, missing root).</summary>
    Task<int> MarkAllAsync(Guid sourceId, AvailabilityStatus status, CancellationToken cancellationToken = default);

    Task CompleteScanAsync(Guid sourceId, AvailabilityStatus availability, DateTimeOffset? scannedUtc, CancellationToken cancellationToken = default);
}
