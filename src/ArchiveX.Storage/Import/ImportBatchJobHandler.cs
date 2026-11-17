using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Import;

public sealed record ImportBatchCheckpoint
{
    public int NextIndex { get; init; }

    public int Imported { get; init; }

    public int Deduplicated { get; init; }

    public int Failed { get; init; }
}

public sealed record ImportBatchResult(int Imported, int Deduplicated, int Failed, int Total);

/// <summary>
/// Imports a list of files into the vault, one at a time, through <see cref="ManagedImporter"/> (which journals each file).
/// Idempotent resume: files whose journal row (linked to this job) is Completed are never imported again, even if the
/// process stopped between the catalog commit and the checkpoint. One file failing never stops the batch; a full vault
/// drive does (the remaining files are left untouched). Originals are only ever read.
/// </summary>
public sealed class ImportBatchJobHandler : IJobHandler
{
    private readonly ManagedImporter _importer;
    private readonly IImportJournal _journal;
    private readonly IManagedStorageLocation _location;
    private readonly IActivityLog _activity;
    private readonly ILogger<ImportBatchJobHandler> _logger;

    public ImportBatchJobHandler(ManagedImporter importer, IImportJournal journal, IManagedStorageLocation location, IActivityLog activity, ILogger<ImportBatchJobHandler> logger)
    {
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public JobKind Kind => JobKind.ManagedImport;

    /// <summary>Interrupted imports wait for the user: the source drive may be gone, and copying large files is their call.</summary>
    public JobTraits Traits { get; } = new(JobResourceClass.Disk) { CanPause = true, Resume = ResumePolicy.UserDecision, DefaultMaxAttempts = 2 };

    public IReadOnlyCollection<string> GetLockKeys(JobRecord job) => [];

    public async Task<JobOutcome> ExecuteAsync(JobContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var ct = context.CancellationToken;
        var payload = context.ReadPayload<ImportBatchPayload>();
        if (payload.Files is not { Count: > 0 })
        {
            throw new JobFailedException("import.empty", "The import job lists no files.", transient: false);
        }

        var cp = context.ReadCheckpoint<ImportBatchCheckpoint>() ?? new ImportBatchCheckpoint();
        var completed = (await _journal.GetForBackgroundJobAsync(context.Job.Id, ct).ConfigureAwait(false))
            .Where(r => r.State == JobState.Completed)
            .Select(r => PathKey.From(r.SourcePath))
            .ToHashSet(StringComparer.Ordinal);
        var vault = new VaultLayout(await _location.GetRootAsync(ct).ConfigureAwait(false));
        var total = payload.Files.Count;

        for (var i = cp.NextIndex; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = payload.Files[i];
            var name = Path.GetFileName(file.Path);
            context.ReportProgress(new JobProgress(i, total, 0, null, name));

            if (Path.IsPathFullyQualified(file.Path) && completed.Contains(PathKey.From(Path.GetFullPath(file.Path))))
            {
                // Committed by an earlier run of this job (the checkpoint after it was lost): count it, do not import twice.
                cp = cp with { NextIndex = i + 1, Imported = cp.Imported + 1 };
                await context.CheckpointAsync(cp, new JobProgress(i + 1, total, 0, null, name)).ConfigureAwait(false);
                continue;
            }

            try
            {
                var result = await _importer.ImportAsync(
                    new ImportRequest(file.Path) { AttachToItemId = file.AttachToItemId, BackgroundJobId = context.Job.Id },
                    new SyncProgress(p => context.ReportProgress(new JobProgress(i, total, p.BytesProcessed, p.TotalBytes, name))),
                    ct).ConfigureAwait(false);

                // Verify the effect before counting it: the blob must be in place.
                if (!File.Exists(vault.BlobPath(result.Hash)))
                {
                    // The file is named in the per-item error (shown in the job's details, never exported); the job's own error
                    // text goes into redacted diagnostic reports, which promise no file names.
                    await context.RecordItemErrorAsync("import.verification", "The vault copy is missing right after import.", file.Path).ConfigureAwait(false);
                    throw new JobFailedException("import.verification", "The vault copy of an imported file is missing right after import.", transient: false);
                }

                cp = cp with
                {
                    Imported = cp.Imported + 1,
                    Deduplicated = cp.Deduplicated + (result.Deduplicated ? 1 : 0),
                };
            }
            catch (ImportException ex) when (ex.Reason is ImportFailure.DiskFull or ImportFailure.InsufficientSpace)
            {
                await context.RecordItemErrorAsync("import." + ex.Reason, ex.Message, file.Path).ConfigureAwait(false);
                await context.CheckpointAsync(cp with { NextIndex = i, Failed = cp.Failed }, new JobProgress(i, total, 0, null, name)).ConfigureAwait(false);
                throw new JobFailedException("io.disk-full",
                    $"The vault drive is full. {cp.Imported} file(s) were imported; the remaining {total - i} were not touched.", transient: false, ex);
            }
            catch (ImportException ex)
            {
                _logger.LogWarning(ex, "Import of {Path} failed ({Reason})", file.Path, ex.Reason);
                await context.RecordItemErrorAsync("import." + ex.Reason, ex.Message, file.Path).ConfigureAwait(false);
                cp = cp with { Failed = cp.Failed + 1 };
            }

            cp = cp with { NextIndex = i + 1 };
            await context.CheckpointAsync(cp, new JobProgress(i + 1, total, 0, null, name)).ConfigureAwait(false);
        }

        var summary = new ImportBatchResult(cp.Imported, cp.Deduplicated, cp.Failed, total);
        var text = $"{cp.Imported} of {total} file(s) imported ({cp.Deduplicated} already in the vault), {cp.Failed} failed. Originals were not modified.";
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Import, cp.Failed == 0 ? ActivityResult.Succeeded : ActivityResult.Warning,
            "import.batch.completed", "Import finished: " + text)
        {
            JobId = context.Job.Id,
            Arguments =
            [
                cp.Imported.ToString(CultureInfo.InvariantCulture),
                total.ToString(CultureInfo.InvariantCulture),
                cp.Deduplicated.ToString(CultureInfo.InvariantCulture),
                cp.Failed.ToString(CultureInfo.InvariantCulture),
            ],
        }, CancellationToken.None).ConfigureAwait(false);
        return new JobOutcome(JobJson.Serialize(summary), text);
    }

    private sealed class SyncProgress(Action<ImportProgress> report) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => report(value);
    }
}
