namespace ArchiveX.Application.Sources;

public enum ScanOutcome
{
    Completed = 0,
    CompletedWithErrors = 1,

    /// <summary>The volume is not connected. Nothing was marked missing or deleted.</summary>
    SourceOffline = 2,

    /// <summary>The volume is present but the source folder is not.</summary>
    SourceMissing = 3,

    /// <summary>Cancelled. Work committed so far is kept; nothing was marked missing.</summary>
    Cancelled = 4,
}

public sealed record ScanProgress(long FilesSeen, long Added, string? CurrentDirectory);

public sealed record ScanError(string Path, string Message);

public sealed record ScanResult(
    Guid SourceId,
    ScanOutcome Outcome,
    long FilesSeen,
    long Added,
    long Updated,
    long Moved,
    long MarkedMissing,
    long MarkedInaccessible,
    long Excluded,
    long SkippedLinks,
    IReadOnlyList<ScanError> Errors,
    long ErrorCount,
    TimeSpan Duration);

/// <summary>
/// Non-destructive reconciliation scan of a registered folder. Files are only read for metadata
/// (no content is opened), links and junctions are not followed, and one unreadable entry never
/// fails the whole scan. Re-running a scan is always safe.
/// </summary>
public interface IFolderScanner
{
    Task<ScanResult> ScanAsync(Guid sourceId, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default);
}
