using System.Buffers;
using System.Security.Cryptography;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Import;

/// <summary>Test seams for failure injection (disk full, crash after finalize). Production uses the defaults.</summary>
internal sealed class ImporterHooks
{
    public Func<string, long?> FreeSpace { get; init; } = ManagedImporter.DefaultFreeSpace;

    public Func<string, long, Stream> CreateStaging { get; init; } = ManagedImporter.DefaultCreateStaging;

    /// <summary>Runs after the blob is in place and before the catalog commit (crash simulation).</summary>
    public Action<Guid>? AfterFinalize { get; init; }

    /// <summary>Phase 10: opens the source (read failures, a drive that disappears mid-copy). Null uses the real file.</summary>
    public Func<string, Stream>? OpenSource { get; init; }
}

/// <summary>
/// Imports a file into the managed vault. The original is opened read-only and is never moved,
/// modified or deleted. Steps: journal entry → streamed copy to staging with SHA-256 → flush to disk →
/// independent re-read verification → atomic rename into <c>blobs/</c> (or deduplicate against a verified
/// existing blob) → catalog + journal commit in one transaction.
/// </summary>
public sealed class ManagedImporter : IManagedImporter
{
    public const long FreeSpaceMargin = 64L * 1024 * 1024;
    private const int BufferSize = 1024 * 1024;

    private readonly IManagedStorageLocation _location;
    private readonly IImportJournal _journal;
    private readonly IContentHasher _hasher;
    private readonly IClock _clock;
    private readonly ILogger<ManagedImporter> _logger;
    private readonly ImporterHooks _hooks;
    private readonly BlobGate _gate;
    private int _active;

    public ManagedImporter(IManagedStorageLocation location, IImportJournal journal, IContentHasher hasher, IClock clock, ILogger<ManagedImporter> logger, BlobGate gate)
        : this(location, journal, hasher, clock, logger, new ImporterHooks(), gate)
    {
    }

    internal ManagedImporter(IManagedStorageLocation location, IImportJournal journal, IContentHasher hasher, IClock clock, ILogger<ManagedImporter> logger, ImporterHooks hooks, BlobGate? gate = null)
    {
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
        _gate = gate ?? new BlobGate();
    }

    /// <summary>Number of imports currently running in this process.</summary>
    public int ActiveImports => Volatile.Read(ref _active);

    public async Task<ImportResult> ImportAsync(ImportRequest request, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SourcePath);
        Interlocked.Increment(ref _active);
        try
        {
            return await ImportCoreAsync(request, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private async Task<ImportResult> ImportCoreAsync(ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        if (!Path.IsPathFullyQualified(request.SourcePath))
        {
            throw new ImportException(ImportFailure.SourceNotFound, "The source path must be absolute.");
        }

        // Phase 9: only ordinary file paths (no device namespace, stream, reserved name or traversal component).
        var checkedPath = PathPolicy.Check(request.SourcePath);
        if (!checkedPath.IsValid)
        {
            throw new ImportException(ImportFailure.UnsafePath, PathPolicy.Describe(checkedPath, "source path"));
        }

        var sourcePath = checkedPath.FullPath!;
        var source = new FileInfo(sourcePath);
        if (!source.Exists)
        {
            throw new ImportException(ImportFailure.SourceNotFound, $"The file '{sourcePath}' does not exist.");
        }

        // A symbolic link or junction is not imported (its target could change between this check and the copy, and the
        // item would be named after the link). Cloud placeholders and other non-link reparse points are ordinary files.
        if (SafeFileSystem.Inspect(sourcePath).IsLink)
        {
            throw new ImportException(ImportFailure.UnsafePath, $"'{sourcePath}' is a symbolic link. Import the file it points to instead.");
        }

        var size = source.Length;
        var lastWrite = source.LastWriteTimeUtc;
        var originZone = ZoneIdentifier.Read(sourcePath); // Mark-of-the-Web: zone number only (Phase 9)
        var vault = new VaultLayout(await _location.GetRootAsync(cancellationToken).ConfigureAwait(false));
        if (vault.Contains(sourcePath) || SafeFileSystem.IsWithinResolved(vault.Root, sourcePath))
        {
            // Also catches a vault reached through a junction, subst drive or 8.3 name (source/destination aliasing).
            throw new ImportException(ImportFailure.CatalogRejected, "Files inside the managed vault cannot be imported again.");
        }

        try
        {
            vault.EnsureCreated();
        }
        catch (UnsafePathException ex)
        {
            throw new ImportException(ImportFailure.UnsafePath, ex.Message, ex);
        }
        if (_hooks.FreeSpace(vault.Root) is long free && free < size + FreeSpaceMargin)
        {
            throw new ImportException(ImportFailure.InsufficientSpace,
                $"Not enough free space in the vault: {size + FreeSpaceMargin:N0} bytes needed (file plus safety margin), {free:N0} available.");
        }

        progress?.Report(new ImportProgress(ImportStage.Preparing, 0, size));
        var stagingPath = vault.NewStagingPath();
        Guid jobId;
        try
        {
            jobId = await _journal.StartAsync(sourcePath, stagingPath, size, request.BackgroundJobId, cancellationToken).ConfigureAwait(false);
        }
        catch (DatabaseFullException ex)
        {
            // Phase 10: nothing was written yet — not even the journal row.
            throw new ImportException(ImportFailure.DiskFull, "The drive that holds the library database is full, so the import was not started. Nothing was copied; the original is untouched.", ex);
        }

        _logger.LogInformation("Import {Job} started: {Source} ({Size} bytes)", jobId, sourcePath, size);

        try
        {
            // Pinned for the whole import: the staging folder cannot be renamed or swapped for a link meanwhile.
            using var staging = vault.OpenStaging();
            var hash = await CopyToStagingAsync(sourcePath, stagingPath, size, lastWrite, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(new ImportProgress(ImportStage.Verifying, 0, size));
            var verification = await _hasher.ComputeFileAsync(
                stagingPath,
                // Synchronous: a Progress<T> posts to the thread pool, so a late "Verifying" report could arrive after "Completed".
                new InlineProgress(b => progress?.Report(new ImportProgress(ImportStage.Verifying, b, size))),
                cancellationToken).ConfigureAwait(false);
            if (verification != hash)
            {
                throw new ImportException(ImportFailure.VerificationFailed, "The copied data did not match the original when read back.");
            }

            await _journal.MarkVerifiedAsync(jobId, hash, cancellationToken).ConfigureAwait(false);

            // Point of no return: from here on cancellation is ignored so the blob is never left half-committed.
            progress?.Report(new ImportProgress(ImportStage.Finalizing, size, size));
            bool deduplicated;
            using (await _gate.AcquireAsync(hash, CancellationToken.None).ConfigureAwait(false))
            {
                deduplicated = await FinalizeAsync(vault, staging, stagingPath, hash, size).ConfigureAwait(false);
            }

            _hooks.AfterFinalize?.Invoke(jobId);

            var now = _clock.UtcNow;
            var blob = new ManagedBlob
            {
                Hash = hash,
                SizeBytes = size,
                RelativePath = ManagedBlob.RelativePathFor(hash),
                StoredUtc = now,
                LastVerifiedUtc = now,
            };
            LibraryItem item;
            try
            {
                item = await _journal.CommitAsync(
                    jobId,
                    new ImportCommit(blob, new NewLibraryItem(source.Name, size) { Description = request.Description }, request.AttachToItemId)
                    {
                        OriginZone = originZone is >= ZoneIdentifier.Internet ? originZone : null,
                    },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (CatalogException ex)
            {
                throw new ImportException(ImportFailure.CatalogRejected, ex.Message, ex);
            }

            progress?.Report(new ImportProgress(ImportStage.Completed, size, size));
            _logger.LogInformation("Import {Job} completed: blob {Hash}, deduplicated {Dedup}", jobId, hash, deduplicated);
            return new ImportResult(jobId, item, hash, deduplicated);
        }
        catch (OperationCanceledException)
        {
            await AbandonAsync(vault, jobId, stagingPath, JobState.Cancelled, "Cancelled by the user. The original file was not modified.").ConfigureAwait(false);
            throw;
        }
        catch (ImportException ex)
        {
            await AbandonAsync(vault, jobId, stagingPath, JobState.Failed, ex.Message).ConfigureAwait(false);
            throw;
        }
        catch (UnsafePathException ex)
        {
            await AbandonAsync(vault, jobId, stagingPath, JobState.Failed, ex.Message).ConfigureAwait(false);
            throw new ImportException(ImportFailure.UnsafePath, ex.Message, ex);
        }
        catch (DatabaseFullException ex)
        {
            // Phase 10: the catalog transaction was rolled back, so the catalog is unchanged. A blob already finalized is a
            // complete, verified copy (never a partial one); it stays in the vault and the next import of the file reuses it.
            await AbandonAsync(vault, jobId, stagingPath, JobState.Failed, "The drive that holds the library database is full; nothing was added to the catalog.").ConfigureAwait(false);
            throw new ImportException(ImportFailure.DiskFull,
                "The drive that holds the library database is full, so the file was not added to the catalog. The original is untouched; any verified vault copy is kept and reused when you import again.", ex);
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            await AbandonAsync(vault, jobId, stagingPath, JobState.Failed, "The vault drive is full.").ConfigureAwait(false);
            throw new ImportException(ImportFailure.DiskFull, "The vault drive ran out of space. The partial copy was removed; the original is untouched.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await AbandonAsync(vault, jobId, stagingPath, JobState.Failed, ex.Message).ConfigureAwait(false);
            throw new ImportException(ImportFailure.SourceUnreadable, ex.Message, ex);
        }
    }

    /// <summary>
    /// Phase 10: puts the bytes of <paramref name="expected"/> back into the vault from a copy the user designated. The source is
    /// opened read-only and never changed. Its content is accepted only when the streamed SHA-256 of the copy equals
    /// <paramref name="expected"/> and an independent re-read of the staging file agrees; then the normal finalization runs (an
    /// existing damaged blob is moved to quarantine, never overwritten or deleted). Returns false (nothing changed) when the
    /// bytes do not match. No catalog row changes here: the blob is already registered.
    /// </summary>
    internal async Task<bool> RestoreBlobAsync(string sourcePath, ContentHash expected, long expectedSize, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _active);
        try
        {
            var checkedPath = PathPolicy.Check(sourcePath);
            if (!checkedPath.IsValid)
            {
                throw new ImportException(ImportFailure.UnsafePath, PathPolicy.Describe(checkedPath, "copy"));
            }

            var path = checkedPath.FullPath!;
            var source = new FileInfo(path);
            if (!source.Exists || source.Length != expectedSize || SafeFileSystem.Inspect(path).IsLink)
            {
                return false;
            }

            var vault = new VaultLayout(await _location.GetRootAsync(cancellationToken).ConfigureAwait(false));
            if (vault.Contains(path) || SafeFileSystem.IsWithinResolved(vault.Root, path))
            {
                throw new ImportException(ImportFailure.CatalogRejected, "A copy inside the managed vault cannot be used to restore it.");
            }

            vault.EnsureCreated();
            if (_hooks.FreeSpace(vault.Root) is long free && free < expectedSize + FreeSpaceMargin)
            {
                throw new ImportException(ImportFailure.InsufficientSpace,
                    $"Not enough free space in the vault: {expectedSize + FreeSpaceMargin:N0} bytes needed (file plus safety margin), {free:N0} available.");
            }

            var stagingPath = vault.NewStagingPath();
            using var staging = vault.OpenStaging();
            try
            {
                var hash = await CopyToStagingAsync(path, stagingPath, expectedSize, source.LastWriteTimeUtc, null, cancellationToken).ConfigureAwait(false);
                if (hash != expected
                    || await _hasher.ComputeFileAsync(stagingPath, null, cancellationToken).ConfigureAwait(false) != expected)
                {
                    DeleteStaging(staging, stagingPath);
                    return false;
                }

                using (await _gate.AcquireAsync(expected, CancellationToken.None).ConfigureAwait(false))
                {
                    await FinalizeAsync(vault, staging, stagingPath, expected, expectedSize).ConfigureAwait(false);
                }

                _logger.LogInformation("Blob {Hash} restored from a user copy after SHA-256 verification", expected);
                return true;
            }
            catch
            {
                DeleteStaging(staging, stagingPath);
                throw;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private async Task<ContentHash> CopyToStagingAsync(string sourcePath, string stagingPath, long size, DateTime lastWrite, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        Stream source;
        try
        {
            source = _hooks.OpenSource?.Invoke(sourcePath) ?? new FileStream(sourcePath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                BufferSize = 0,
            });
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ImportException(ImportFailure.SourceNotFound, $"The file '{sourcePath}' no longer exists.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ImportException(ImportFailure.SourceUnreadable, $"The file '{sourcePath}' cannot be read: {ex.Message}", ex);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long copied = 0;
        try
        {
            await using (source.ConfigureAwait(false))
            {
                var destination = _hooks.CreateStaging(stagingPath, size);
                await using (destination.ConfigureAwait(false))
                {
                    int read;
                    var lastReport = 0L;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        hash.AppendData(buffer, 0, read);
                        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        copied += read;
                        if (copied - lastReport >= 8 * BufferSize || copied == size)
                        {
                            lastReport = copied;
                            progress?.Report(new ImportProgress(ImportStage.Copying, copied, size));
                        }
                    }

                    await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (destination is FileStream file)
                    {
                        file.Flush(flushToDisk: true);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var after = new FileInfo(sourcePath);
        if (copied != size || !after.Exists || after.Length != size || after.LastWriteTimeUtc != lastWrite)
        {
            throw new ImportException(ImportFailure.SourceChangedDuringCopy,
                "The file changed while it was being copied. Close any program using it and import again.");
        }

        return ContentHash.FromBytes(hash.GetHashAndReset());
    }

    /// <summary>Moves the verified staging file into place, or deduplicates against a verified existing blob.</summary>
    private async Task<bool> FinalizeAsync(VaultLayout vault, OwnedDirectory staging, string stagingPath, ContentHash hash, long size)
    {
        // blobs\ab\cd is created and pinned; a link anywhere below the vault root is refused, never written through.
        using var blobs = vault.OpenBlobDirectory(hash);
        var blobName = hash.Value;
        var blobPath = blobs.PathOf(blobName);
        var stagingName = Path.GetFileName(stagingPath);

        if (File.Exists(blobPath))
        {
            if (await IsValidBlobAsync(blobPath, hash, size).ConfigureAwait(false))
            {
                DeleteStaging(staging, stagingPath);
                return true;
            }

            // Content-addressed data that no longer matches its address: keep it aside, never overwrite or delete.
            using var quarantine = vault.OpenQuarantine();
            var quarantined = vault.QuarantinePathFor(hash, _clock.UtcNow);
            blobs.MoveFile(blobName, quarantine, Path.GetFileName(quarantined), replace: false);
            _logger.LogWarning("Existing blob {Hash} failed verification and was moved to {Quarantine}", hash, quarantined);
        }

        try
        {
            staging.MoveFile(stagingName, blobs, blobName, replace: false);
        }
        catch (IOException ex) when (ex is not UnsafePathException && File.Exists(blobPath))
        {
            // Another import stored the same content concurrently.
            if (await IsValidBlobAsync(blobPath, hash, size).ConfigureAwait(false))
            {
                DeleteStaging(staging, stagingPath);
                return true;
            }

            throw;
        }

        File.SetAttributes(blobPath, File.GetAttributes(blobPath) | FileAttributes.ReadOnly);
        return false;
    }

    private async Task<bool> IsValidBlobAsync(string blobPath, ContentHash hash, long size)
    {
        try
        {
            return new FileInfo(blobPath).Length == size
                && await _hasher.ComputeFileAsync(blobPath, null, CancellationToken.None).ConfigureAwait(false) == hash;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private async Task AbandonAsync(VaultLayout vault, Guid jobId, string stagingPath, JobState state, string reason)
    {
        try
        {
            using var staging = vault.OpenStaging(create: false);
            DeleteStaging(staging, stagingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Includes a staging folder that is (now) a link: nothing is deleted through it; recovery reports it.
            _logger.LogWarning(ex, "Staging file {Path} could not be removed; startup recovery will retry", stagingPath);
        }
        try
        {
            await _journal.EndAsync(jobId, state, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            _logger.LogError(ex, "Could not record the end of import {Job}; recovery will mark it interrupted", jobId);
        }

        _logger.LogWarning("Import {Job} ended as {State}: {Reason}", jobId, state, reason);
    }

    /// <summary>Deletes only ArchiveX staging files, never anything else.</summary>
    private void DeleteStaging(OwnedDirectory staging, string stagingPath)
    {
        if (!VaultLayout.IsStagingName(Path.GetFileName(stagingPath))
            || !string.Equals(Domain.Library.PathKey.From(Path.GetDirectoryName(stagingPath)!), Domain.Library.PathKey.From(staging.FullPath), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            staging.DeleteFile(Path.GetFileName(stagingPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Staging file {Path} could not be removed; startup recovery will retry", stagingPath);
        }
    }

    private static bool IsDiskFull(IOException ex) => (ex.HResult & 0xFFFF) is 112 or 39;

    internal static long? DefaultFreeSpace(string root)
    {
        try
        {
            var drive = Path.GetPathRoot(root);
            return string.IsNullOrEmpty(drive) || drive.StartsWith(@"\\", StringComparison.Ordinal) ? null : new DriveInfo(drive).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // unknown: rely on disk-full handling during the copy
        }
    }

    internal static Stream DefaultCreateStaging(string path, long size) =>
        new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            BufferSize = 0,
            PreallocationSize = size,
        });
}

internal sealed class InlineProgress(Action<long> report) : IProgress<long>
{
    public void Report(long value) => report(value);
}
