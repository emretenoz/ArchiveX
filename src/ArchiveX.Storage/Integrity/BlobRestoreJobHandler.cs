using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Integrity;

/// <summary>
/// Phase 10: restores missing or damaged vault blobs from a folder the user designated (their own backup of the vault, or a folder
/// holding the original files). Read-only towards that folder: links are not followed and nothing in it is changed. A blob is
/// restored only from a file whose SHA-256 equals the blob's address (checked while copying and again by re-reading the staged
/// copy); a damaged blob being replaced is moved to quarantine, never deleted. Blobs without a matching copy are reported as not
/// recoverable from that folder.
/// </summary>
public sealed class BlobRestoreJobHandler : IJobHandler
{
    private const int PageSize = 500;
    private const long MaxFilesExamined = 2_000_000;
    private const int SampleLimit = 50;

    private readonly IIntegrityStore _store;
    private readonly IManagedStorageLocation _location;
    private readonly ManagedImporter _importer;
    private readonly IContentHasher _hasher;
    private readonly IActivityLog _activity;
    private readonly IClock _clock;
    private readonly ILogger<BlobRestoreJobHandler> _logger;

    public BlobRestoreJobHandler(IIntegrityStore store, IManagedStorageLocation location, ManagedImporter importer, IContentHasher hasher, IActivityLog activity, IClock clock, ILogger<BlobRestoreJobHandler> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JobKind Kind => JobKind.BlobRestore;

    /// <summary>Copies the user's files: after an interruption it waits for the user (the folder's drive may be gone).</summary>
    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = false, Resume = ResumePolicy.UserDecision, DefaultMaxAttempts = 1 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var payload = context.ReadPayload<BlobRestorePayload>();
        var check = PathPolicy.Check(payload.Folder);
        if (!check.IsValid || !Directory.Exists(check.FullPath))
        {
            throw new JobFailedException("restore.folder", "The folder with the copy does not exist or is not an ordinary folder.", transient: false);
        }

        var folder = check.FullPath!;
        var vault = new VaultLayout(await _location.GetRootAsync(ct).ConfigureAwait(false));
        if (!ManagedBlobVerifier.IsReachable(vault))
        {
            throw new JobFailedException("vault.unavailable", "The vault folder is not reachable. Connect the drive that holds it and try again.", transient: false);
        }

        if (SafeFileSystem.OverlapsResolved(folder, vault.Root))
        {
            throw new JobFailedException("restore.folder", "Choose a folder outside the managed vault (your own copy of the files).", transient: false);
        }

        // 1. What needs restoring: blobs whose vault file is absent now, or whose last verification found damaged bytes.
        var needed = new Dictionary<string, BlobRecord>(StringComparer.Ordinal);
        string? after = null;
        while (true)
        {
            var page = await _store.GetBlobsAsync(after, PageSize, ct).ConfigureAwait(false);
            if (page.Count == 0)
            {
                break;
            }

            after = page[^1].Hash.Value;
            foreach (var blob in page)
            {
                if (blob.Status is BlobVerificationStatus.HashMismatch or BlobVerificationStatus.SizeMismatch || !File.Exists(vault.BlobPath(blob.Hash)))
                {
                    needed[blob.Hash.Value] = blob;
                }
            }
        }

        if (needed.Count == 0)
        {
            return new JobOutcome(JobJson.Serialize(new BlobRestoreResult(0, 0, 0, 0, 0, 0)), "No vault file needs restoring.");
        }

        // 2. Candidates in the user's folder, by size only (names are a hint: a file named like the hash is tried first).
        var sizes = needed.Values.Select(b => b.SizeBytes).ToHashSet();
        var bySize = new Dictionary<long, List<string>>();
        long examined = 0;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (++examined > MaxFilesExamined)
            {
                throw new JobFailedException("restore.too-many-files", $"The folder holds more than {MaxFilesExamined:N0} files. Choose the folder that holds the copy more precisely.", transient: false);
            }

            if (examined % 5000 == 0)
            {
                context.ReportProgress(new JobProgress(0, needed.Count, 0, null, "scan"));
            }

            long length;
            try
            {
                length = file.Length;
            }
            catch (IOException)
            {
                continue;
            }

            if (sizes.Contains(length))
            {
                if (!bySize.TryGetValue(length, out var list))
                {
                    bySize[length] = list = [];
                }

                list.Add(file.FullName);
            }
        }

        // 3. Restore each needed blob from the first candidate whose SHA-256 matches. Each candidate is hashed at most once.
        var hashed = new Dictionary<string, ContentHash>(StringComparer.OrdinalIgnoreCase);
        int restored = 0, notFound = 0, mismatched = 0, failed = 0, done = 0;
        var notRestored = new List<string>();
        var results = new List<BlobCheckResult>();
        foreach (var blob in needed.Values.OrderBy(b => b.Hash.Value, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            context.ReportProgress(new JobProgress(done++, needed.Count, 0, null, blob.Hash.Value[..12]));
            var candidates = bySize.TryGetValue(blob.SizeBytes, out var list)
                ? list.OrderByDescending(p => Path.GetFileName(p).Equals(blob.Hash.Value, StringComparison.OrdinalIgnoreCase)).ToList()
                : [];
            var ok = false;
            var sawCandidate = false;
            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!hashed.TryGetValue(candidate, out var hash))
                    {
                        hash = await _hasher.ComputeFileAsync(candidate, null, ct).ConfigureAwait(false);
                        hashed[candidate] = hash;
                    }

                    if (hash != blob.Hash)
                    {
                        continue;
                    }

                    sawCandidate = true;
                    if (await _importer.RestoreBlobAsync(candidate, blob.Hash, blob.SizeBytes, ct).ConfigureAwait(false))
                    {
                        ok = true;
                        break;
                    }
                }
                catch (ImportException ex) when (ex.Reason is ImportFailure.DiskFull or ImportFailure.InsufficientSpace)
                {
                    throw new JobFailedException("io.disk-full", $"The vault drive is full. {restored} vault file(s) were restored before it filled up.", transient: false, ex);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImportException)
                {
                    _logger.LogWarning(ex, "A copy of blob {Hash} could not be used", blob.Hash);
                    await context.RecordItemErrorAsync("restore.copy-unusable", ex.Message, blob.Hash.Value).ConfigureAwait(false);
                    failed++;
                }
            }

            if (ok)
            {
                restored++;
                results.Add(new BlobCheckResult(blob.Hash, BlobVerificationStatus.Verified, "Restored from a user copy (SHA-256 verified).", _clock.UtcNow));
            }
            else
            {
                if (sawCandidate)
                {
                    mismatched++;
                }
                else
                {
                    notFound++;
                }

                if (notRestored.Count < SampleLimit)
                {
                    notRestored.Add(blob.Hash.Value);
                }
            }

            if (results.Count >= 50)
            {
                await _store.SaveBlobResultsAsync(results, CancellationToken.None).ConfigureAwait(false);
                results.Clear();
            }
        }

        if (results.Count > 0)
        {
            await _store.SaveBlobResultsAsync(results, CancellationToken.None).ConfigureAwait(false);
        }

        var summary = new BlobRestoreResult(needed.Count, restored, notFound, mismatched, failed, examined) { NotRestoredSample = notRestored };
        var text = $"{restored} of {needed.Count} vault file(s) restored from the copy (SHA-256 verified); {needed.Count - restored} could not be restored from this folder.";
        _logger.LogInformation("Blob restore: {Restored} of {Needed} restored, {NotFound} without a copy, {Files} file(s) examined", restored, needed.Count, notFound, examined);
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Recovery, restored == needed.Count ? ActivityResult.Succeeded : ActivityResult.Warning,
            "recovery.blobs.restored", text)
        {
            JobId = context.Job.Id,
            Arguments = [restored.ToString(CultureInfo.InvariantCulture), needed.Count.ToString(CultureInfo.InvariantCulture), (needed.Count - restored).ToString(CultureInfo.InvariantCulture)],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(summary), text);
    }
}
