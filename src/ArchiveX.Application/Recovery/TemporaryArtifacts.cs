using System.Globalization;
using ArchiveX.Application.Activity;
using ArchiveX.Domain.Jobs;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Recovery;

/// <summary>A leftover temporary file or folder that ArchiveX created itself and no running operation uses.</summary>
public sealed record TemporaryArtifact(string Source, string Path, long SizeBytes, DateTimeOffset LastWriteUtc, string Reason);

/// <summary>Finds and deletes one kind of ArchiveX-owned temporary data. Each source re-validates paths before deleting.</summary>
public interface ITemporaryArtifactSource
{
    string Name { get; }

    Task<IReadOnlyList<TemporaryArtifact>> FindAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes the artifact only if it still belongs to this source and is still unused.</summary>
    Task<bool> TryDeleteAsync(TemporaryArtifact artifact, CancellationToken cancellationToken = default);
}

public sealed record CleanupReport(int Deleted, long BytesFreed, IReadOnlyList<string> Failed);

/// <summary>
/// Recovery: safe cleanup of abandoned temporary artifacts (import staging copies, "open with" copies). Two steps: list
/// (the UI shows every affected path) and delete exactly the confirmed list. Each deletion is re-checked by its source,
/// verified afterwards and recorded in the activity history. User files, blobs and quarantined data are never candidates.
/// </summary>
public sealed class TemporaryArtifactService
{
    private readonly IReadOnlyList<ITemporaryArtifactSource> _sources;
    private readonly IActivityLog _activity;
    private readonly ILogger<TemporaryArtifactService> _logger;

    public TemporaryArtifactService(IEnumerable<ITemporaryArtifactSource> sources, IActivityLog activity, ILogger<TemporaryArtifactService> logger)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToArray();
        _activity = activity ?? throw new ArgumentNullException(nameof(activity));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<TemporaryArtifact>> FindAsync(CancellationToken cancellationToken = default)
    {
        var all = new List<TemporaryArtifact>();
        foreach (var source in _sources)
        {
            all.AddRange(await source.FindAsync(cancellationToken).ConfigureAwait(false));
        }

        return all;
    }

    public async Task<CleanupReport> DeleteAsync(IReadOnlyList<TemporaryArtifact> confirmed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        var deleted = 0;
        long freed = 0;
        var failed = new List<string>();
        foreach (var artifact in confirmed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = _sources.FirstOrDefault(s => string.Equals(s.Name, artifact.Source, StringComparison.Ordinal));
            var ok = source is not null && await source.TryDeleteAsync(artifact, cancellationToken).ConfigureAwait(false);
            if (ok && !File.Exists(artifact.Path) && !Directory.Exists(artifact.Path))
            {
                deleted++;
                freed += artifact.SizeBytes;
            }
            else
            {
                failed.Add(artifact.Path);
            }
        }

        _logger.LogInformation("Temporary cleanup: {Deleted} removed ({Bytes} bytes), {Failed} kept", deleted, freed, failed.Count);
        await _activity.RecordAsync(new NewActivity(ActivityCategory.Recovery, failed.Count == 0 ? ActivityResult.Succeeded : ActivityResult.Warning,
            "recovery.cleanup", $"Removed {deleted} abandoned temporary item(s) ({freed} bytes); {failed.Count} could not be removed.")
        {
            Arguments = [deleted.ToString(CultureInfo.InvariantCulture), freed.ToString(CultureInfo.InvariantCulture), failed.Count.ToString(CultureInfo.InvariantCulture)],
            ErrorDetails = failed.Count == 0 ? null : string.Join("\n", failed.Take(20)),
        }, CancellationToken.None).ConfigureAwait(false);
        return new CleanupReport(deleted, freed, failed);
    }
}
