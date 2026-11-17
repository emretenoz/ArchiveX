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

    /// <summary>
    /// Rebuilds the full-text index from the catalog tables (recovery and maintenance). Phase 12: runs as a sequence of short
    /// write transactions (audit AUD-021); cancellation stops between batches and leaves a partial index that a later rebuild
    /// completes (<see cref="ISearchIndexMaintenance"/>).
    /// </summary>
    Task<int> RebuildIndexAsync(CancellationToken cancellationToken = default);
}

/// <summary>State of the derived search tables (Phase 12).</summary>
/// <param name="TrigramReady">Name search uses the trigram pre-filter (every document has its trigram row).</param>
/// <param name="RebuildInProgress">A full rebuild started and has not completed (full-text results are incomplete).</param>
/// <param name="RebuildAfter">The last item id indexed by the rebuild in progress.</param>
public sealed record SearchIndexState(bool TrigramReady, bool RebuildInProgress, Guid? RebuildAfter, long Documents, long Items);

/// <summary>
/// Step-wise maintenance of the derived search tables, used by the search-index job (progress, cancellation and resume
/// between steps). Every step is its own short write transaction; the catalog tables are only read.
/// </summary>
public interface ISearchIndexMaintenance
{
    Task<SearchIndexState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Empties both full-text tables and the document map; until <see cref="CompleteAsync"/> results are incomplete.</summary>
    Task BeginRebuildAsync(CancellationToken cancellationToken = default);

    /// <summary>Indexes the next <paramref name="limit"/> items after <paramref name="after"/> (id order); null when done.</summary>
    Task<Guid?> IndexBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>Adds the missing trigram rows of the next <paramref name="limit"/> documents after <paramref name="afterDoc"/>; null when done.</summary>
    Task<long?> BackfillTrigramBatchAsync(long afterDoc, int limit, CancellationToken cancellationToken = default);

    /// <summary>Marks the index complete: name search may use the trigram table.</summary>
    Task CompleteAsync(CancellationToken cancellationToken = default);
}
