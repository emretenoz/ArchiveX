using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Sources;

public sealed record SourceSummary(Source Source, long ItemCount, long TotalBytes);

/// <summary>How many items a change of exclusions moves to ArchiveX Trash and brings back from it.</summary>
public sealed record ExclusionChange(int ToTrash, int Restored);

/// <summary>
/// Registered folders indexed in place (referenced storage). Registering or removing a source
/// never modifies, moves or deletes any file inside it.
/// </summary>
public interface ISourceService
{
    /// <summary>Registers an existing folder.</summary>
    /// <exception cref="ArgumentException">The path is not an absolute path to an existing folder.</exception>
    /// <exception cref="Catalog.CatalogConflictException">
    /// The folder is already registered, overlaps another source, or overlaps ArchiveX's own data or vault.
    /// </exception>
    Task<Source> RegisterAsync(string rootPath, string? displayName = null, CancellationToken cancellationToken = default);

    Task<Source?> GetAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>Every source with its item count and total size. Counting reads every location of a source: about 2 s for a source
    /// holding 900,000 files (Phase 11 measurement); use <see cref="ListSourcesAsync"/> when only names are needed.</summary>
    Task<IReadOnlyList<SourceSummary>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Every source without counts (filter lists, menus): one indexed read, independent of the catalog size.</summary>
    Task<IReadOnlyList<Source>> ListSourcesAsync(CancellationToken cancellationToken = default);

    /// <summary>Exclusion patterns (file or folder names, <c>*</c> and <c>?</c> wildcards) in addition to the defaults.</summary>
    Task<IReadOnlyList<string>> GetExclusionsAsync(Guid sourceId, CancellationToken cancellationToken = default);

    Task SetExclusionsAsync(Guid sourceId, IReadOnlyList<string> patterns, CancellationToken cancellationToken = default);

    /// <summary>ADR-165: the folders this registered folder leaves out.</summary>
    Task<ExclusionSettings> GetExclusionSettingsAsync(Guid sourceId, CancellationToken cancellationToken = default);

    /// <summary>What saving <paramref name="settings"/> would move to and from Trash. Nothing is changed.</summary>
    Task<ExclusionChange> PreviewExclusionSettingsAsync(Guid sourceId, ExclusionSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Saves the exclusions. Changes the catalog only: files on disk are never touched.</summary>
    Task<ExclusionChange> SetExclusionSettingsAsync(Guid sourceId, ExclusionSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Unregisters a source that has no catalogued files. Files on disk are never touched.</summary>
    /// <exception cref="Catalog.CatalogConflictException">Items from this source are still in the catalog.</exception>
    Task RemoveAsync(Guid sourceId, CancellationToken cancellationToken = default);
}
