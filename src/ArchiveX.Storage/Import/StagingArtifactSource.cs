using ArchiveX.Application.Recovery;
using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;
using ArchiveX.Storage.Vault;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Storage.Import;

/// <summary>
/// Import staging copies (<c>vault/staging/&lt;32 hex&gt;.partial</c>) left behind when no import is running. A staging file
/// is a temporary duplicate made by ArchiveX — never an original and never a blob — so removing it loses nothing. Listing
/// skips links; deletion re-validates the path and goes through the pinned staging folder by handle.
/// </summary>
public sealed class StagingArtifactSource : ITemporaryArtifactSource
{
    private readonly IManagedStorageLocation _location;
    private readonly IImportJournal _journal;
    private readonly ManagedImporter _importer;
    private readonly ILogger<StagingArtifactSource> _logger;

    public StagingArtifactSource(IManagedStorageLocation location, IImportJournal journal, ManagedImporter importer, ILogger<StagingArtifactSource> logger)
    {
        _location = location ?? throw new ArgumentNullException(nameof(location));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _importer = importer ?? throw new ArgumentNullException(nameof(importer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string Name => "staging";

    public async Task<IReadOnlyList<TemporaryArtifact>> FindAsync(CancellationToken cancellationToken = default)
    {
        if (_importer.ActiveImports > 0)
        {
            return [];
        }

        var vault = new VaultLayout(await _location.GetRootAsync(cancellationToken).ConfigureAwait(false));
        if (!Directory.Exists(vault.Staging) || SafeFileSystem.Inspect(vault.Staging).IsReparsePoint)
        {
            return [];
        }

        var inUse = await InUseAsync(cancellationToken).ConfigureAwait(false);
        return new DirectoryInfo(vault.Staging)
            .EnumerateFiles("*" + VaultLayout.StagingExtension, new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(f => vault.IsStagingFile(f.FullName) && !inUse.Contains(f.FullName))
            .Select(f => new TemporaryArtifact(Name, f.FullName, f.Length, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                "Partial import copy with no running import."))
            .ToArray();
    }

    public async Task<bool> TryDeleteAsync(TemporaryArtifact artifact, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var vault = new VaultLayout(await _location.GetRootAsync(cancellationToken).ConfigureAwait(false));
        if (_importer.ActiveImports > 0 || !vault.IsStagingFile(artifact.Path)
            || (await InUseAsync(cancellationToken).ConfigureAwait(false)).Contains(Path.GetFullPath(artifact.Path)))
        {
            return false;
        }

        try
        {
            using var staging = vault.OpenStaging(create: false);
            staging.DeleteFile(Path.GetFileName(artifact.Path));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Staging file {Path} could not be removed", artifact.Path);
            return false;
        }
    }

    private async Task<HashSet<string>> InUseAsync(CancellationToken cancellationToken) =>
        (await _journal.GetUnfinishedAsync(cancellationToken).ConfigureAwait(false))
            .Where(j => j.StagingPath is not null && PathPolicy.Check(j.StagingPath).IsValid)
            .Select(j => Path.GetFullPath(j.StagingPath!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
