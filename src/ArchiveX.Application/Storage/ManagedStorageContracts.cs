using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Storage;

/// <summary>Location of the managed vault (content-addressed blob store).</summary>
public interface IManagedStorageLocation
{
    Task<string> GetRootAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the vault root. Refused while blobs are registered (ArchiveX never moves stored data
    /// silently) or when the folder overlaps a referenced source.
    /// </summary>
    Task SetRootAsync(string path, CancellationToken cancellationToken = default);
}

public sealed record ImportRequest(string SourcePath)
{
    public string? Description { get; init; }

    /// <summary>Add the managed copy to this existing item instead of creating a new item.</summary>
    public Guid? AttachToItemId { get; init; }

    /// <summary>The background job (import batch) this file belongs to; recorded in the journal for idempotent resume.</summary>
    public Guid? BackgroundJobId { get; init; }
}

public enum ImportStage
{
    Preparing = 0,
    Copying = 1,
    Verifying = 2,
    Finalizing = 3,
    Completed = 4,
}

public sealed record ImportProgress(ImportStage Stage, long BytesProcessed, long TotalBytes);

public sealed record ImportResult(Guid JobId, LibraryItem Item, ContentHash Hash, bool Deduplicated);

public enum ImportFailure
{
    SourceNotFound = 1,
    SourceUnreadable = 2,
    InsufficientSpace = 3,
    DiskFull = 4,
    SourceChangedDuringCopy = 5,
    VerificationFailed = 6,
    CatalogRejected = 7,

    /// <summary>The source is a link or not an ordinary path, or a vault folder is a link (Phase 9). Nothing was written.</summary>
    UnsafePath = 8,
}

/// <summary>An import failed. The original file is untouched and temporary data was removed.</summary>
public class ImportException : Exception
{
    public ImportException()
    {
    }

    public ImportException(string message)
        : base(message)
    {
    }

    public ImportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public ImportException(ImportFailure reason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }

    public ImportFailure Reason { get; }
}

/// <summary>
/// Copies a file into the managed vault: copy (never move) to staging while hashing, verify by
/// re-reading, finalize atomically, then commit catalog and journal in one transaction.
/// </summary>
public interface IManagedImporter
{
    /// <exception cref="ImportException">The import failed; nothing was left behind except the journal entry.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; temporary data was removed.</exception>
    Task<ImportResult> ImportAsync(ImportRequest request, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default);
}

public sealed record ImportJobRecord(
    Guid Id,
    JobState State,
    string SourcePath,
    string? StagingPath,
    long? ExpectedSize,
    ContentHash Hash,
    Guid? ItemId,
    string? Error,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc)
{
    /// <summary>Import batch job that started this file import, if any.</summary>
    public Guid? BackgroundJobId { get; init; }
}

/// <param name="Blob">The verified blob.</param>
/// <param name="Item">Name, size and description of the imported file.</param>
/// <param name="AttachToItemId">Existing item that gets the managed copy, or null for a new item.</param>
public sealed record ImportCommit(ManagedBlob Blob, NewLibraryItem Item, Guid? AttachToItemId)
{
    /// <summary>Windows security zone of the original (Mark-of-the-Web, 3 = Internet), recorded so "Open with" copies keep it.</summary>
    public int? OriginZone { get; init; }
}

/// <summary>Recovery journal for imports. Every import is recorded before any file is written.</summary>
public interface IImportJournal
{
    Task<Guid> StartAsync(string sourcePath, string stagingPath, long expectedSize, CancellationToken cancellationToken = default);

    Task<Guid> StartAsync(string sourcePath, string stagingPath, long expectedSize, Guid? backgroundJobId, CancellationToken cancellationToken = default);

    /// <summary>Per-file journal rows created by one import batch job (to skip files already imported after a resume).</summary>
    Task<IReadOnlyList<ImportJobRecord>> GetForBackgroundJobAsync(Guid backgroundJobId, CancellationToken cancellationToken = default);

    Task MarkVerifiedAsync(Guid jobId, ContentHash hash, CancellationToken cancellationToken = default);

    /// <summary>Registers the blob, adds the item (or copy) and completes the job in a single transaction.</summary>
    Task<LibraryItem> CommitAsync(Guid jobId, ImportCommit commit, CancellationToken cancellationToken = default);

    Task EndAsync(Guid jobId, JobState state, string reason, CancellationToken cancellationToken = default);

    /// <summary>Jobs still Pending or Running (after a crash: interrupted imports).</summary>
    Task<IReadOnlyList<ImportJobRecord>> GetUnfinishedAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ImportJobRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default);
}

public sealed record RecoveryReport(int InterruptedJobs, int StagingFilesRemoved, int OrphanBlobsKept, IReadOnlyList<string> Notes);

/// <summary>Cleans up after imports interrupted by a crash or power loss. Never deletes user files or blobs.</summary>
public interface IImportRecovery
{
    Task<RecoveryReport> RecoverAsync(CancellationToken cancellationToken = default);
}
