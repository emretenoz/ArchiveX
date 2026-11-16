using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Catalog;

public sealed record SearchRequest(string Text)
{
    public const int MaxTextLength = 256;
    public const int MaxTerms = 16;

    public int Limit { get; init; } = 50;

    public bool IncludeTrashed { get; init; }
}

public sealed record SearchHit(LibraryItem Item, double Rank);

/// <summary>
/// Full-text search over names, extensions, paths, descriptions, tags and collections.
/// User input is never interpreted as FTS syntax: every term is quoted and prefix-matched.
/// </summary>
public interface ICatalogSearch
{
    Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default);

    /// <summary>Rebuilds the full-text index from the catalog tables (recovery and maintenance).</summary>
    Task<int> RebuildIndexAsync(CancellationToken cancellationToken = default);
}
