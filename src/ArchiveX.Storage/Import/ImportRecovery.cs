using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Import;

/// <summary>
/// Startup recovery for imports interrupted by a crash or power loss. The journal is the source of truth:
/// every unfinished job is marked Interrupted, its staging copy (a temporary duplicate, never the original)
/// is removed, and any verified blob it produced is kept so a retry reuses it. Nothing else is deleted.
/// <para>
/// Phase 9: journal rows are not trusted blindly. A recorded staging path is deleted only when it has exactly the form
/// ArchiveX creates (<c>vault\staging\&lt;32 hex&gt;.partial</c>), and deletion goes through the pinned staging folder by
/// handle; if <c>staging</c> is a link, nothing is deleted and the problem is reported.
/// </para>
/// </summary>
public sealed class ImportRecovery : IImportRecovery
{
    private readonly IImportJournal _journal;
    private readonly IManagedStorageLocation _location;
    private readonly ManagedImporter _importer;
    private readonly ILogger<ImportRecovery> _logger;

    public ImportRecovery(IImportJournal journal, IManagedStorageLocation location, ManagedImporter importer, ILogger<ImportRecovery> logger)
    {
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
    {
        if (_importer.ActiveImports > 0)
        {
            throw new InvalidOperationException("Recovery cannot run while imports are in progress.");
        }

        var vault = new VaultLayout(await _location.GetRootAsync(cancellationToken).ConfigureAwait(false));
        var notes = new List<string>();
        var removed = 0;
        var keptBlobs = 0;

        OwnedDirectory? staging = null;
        try
        {
            if (Directory.Exists(vault.Staging))
            {
                staging = vault.OpenStaging(create: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "The vault staging folder cannot be used safely; no staging file is removed");
            notes.Add("The vault's staging folder is a link or cannot be opened; temporary import data was not removed: " + ex.Message);
        }

        using (staging)
        {
            var unfinished = await _journal.GetUnfinishedAsync(cancellationToken).ConfigureAwait(false);
            foreach (var job in unfinished)
            {
                if (staging is not null && job.StagingPath is { } path && vault.IsStagingFile(path) && TryDelete(staging, Path.GetFileName(path)))
                {
                    removed++;
                }

                if (!job.Hash.IsEmpty && File.Exists(vault.BlobPath(job.Hash)))
                {
                    keptBlobs++;
                    notes.Add($"Verified data for '{job.SourcePath}' was kept in the vault; importing the file again will reuse it.");
                }

                await _journal.EndAsync(job.Id, JobState.Interrupted,
                    "Interrupted (ArchiveX closed unexpectedly). Temporary data was removed and the original file was never modified. Import it again to finish.",
                    cancellationToken).ConfigureAwait(false);
                notes.Add($"Interrupted import of '{job.SourcePath}' recovered.");
            }

            // Staging files without a running job (for example from a crash before the journal row was durable).
            if (staging is not null)
            {
                foreach (var stray in staging.EnumerateFiles("*" + VaultLayout.StagingExtension).Where(VaultLayout.IsStagingName).ToArray())
                {
                    if (TryDelete(staging, stray))
                    {
                        removed++;
                    }
                }
            }

            if (unfinished.Count > 0 || removed > 0)
            {
                _logger.LogWarning("Import recovery: {Jobs} interrupted job(s), {Removed} staging file(s) removed, {Kept} verified blob(s) kept",
                    unfinished.Count, removed, keptBlobs);
            }

            return new RecoveryReport(unfinished.Count, removed, keptBlobs, notes);
        }
    }

    private bool TryDelete(OwnedDirectory staging, string name)
    {
        try
        {
            return staging.DeleteFile(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Staging file {Name} could not be removed", name);
            return false;
        }
    }
}
