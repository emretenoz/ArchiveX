using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteCatalogSearch : ICatalogSearch, ISearchIndexMaintenance
{
    public const int MaxLimit = 500;

    // Shared with filtered queries so ranking is identical everywhere.
    private const string RankExpression = ItemQuerySql.RankExpression;

    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteCatalogSearch(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 1 or > MaxLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"Limit must be 1-{MaxLimit}.");
        }

        var match = BuildMatchExpression(request.Text);
        if (match is null)
        {
            return Task.FromResult<IReadOnlyList<SearchHit>>([]);
        }

        return _db.ReadAsync<IReadOnlyList<SearchHit>>(
            c =>
            {
                var hits = new List<SearchHit>();
                using var command = c.Command(null, $"""
                    SELECT {ItemRows.Columns}, {RankExpression} AS rank
                    FROM ItemSearch
                    JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid
                    JOIN LibraryItems i ON i.id = d.item_id
                    WHERE ItemSearch MATCH $q AND ($trash = 1 OR i.trashed_utc IS NULL)
                    ORDER BY rank, i.sort_name, i.id
                    LIMIT $limit
                    """,
                    ("$q", match), ("$trash", request.IncludeTrashed ? 1 : 0), ("$limit", request.Limit));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    hits.Add(new SearchHit(ItemRows.ReadItem(reader), -reader.GetDouble(ItemRows.ColumnCount)));
                }

                return hits;
            },
            cancellationToken);
    }

    /// <summary>Items per rebuild transaction: about 0.1–0.3 s of work, so other writers wait at most that long (AUD-021).</summary>
    public const int RebuildBatchSize = 1000;

    /// <summary>Search documents per trigram backfill transaction (≈ 0.1 s at 1M items).</summary>
    public const int BackfillBatchSize = 5000;

    /// <summary>
    /// Pause after each rebuild or backfill batch. A waiting writer retries its lock at most every 100 ms (SQLite busy handler),
    /// so a gap of that length lets it in instead of losing the race to the next batch (measured: up to 9.4 s waits without it).
    /// </summary>
    public static TimeSpan BatchPause { get; set; } = TimeSpan.FromMilliseconds(100);

    public async Task<int> RebuildIndexAsync(CancellationToken cancellationToken = default)
    {
        await BeginRebuildAsync(cancellationToken).ConfigureAwait(false);
        var indexed = 0;
        Guid? after = null;
        while (await IndexBatchAsync(after, RebuildBatchSize, cancellationToken).ConfigureAwait(false) is { } last)
        {
            after = last;
            indexed += RebuildBatchSize;
            await Task.Delay(BatchPause, cancellationToken).ConfigureAwait(false);
        }

        await CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        return (int)Math.Min(int.MaxValue, (await GetStateAsync(CancellationToken.None).ConfigureAwait(false)).Documents);
    }

    public Task<SearchIndexState> GetStateAsync(CancellationToken cancellationToken = default) =>
        _db.ReadAsync(
            c =>
            {
                var after = LibrarySettings.Get(c, null, SearchIndexWriter.RebuildStateKey);
                return new SearchIndexState(
                    SearchIndexWriter.TrigramReady(c, null),
                    after is not null,
                    string.IsNullOrEmpty(after) ? null : after.ToGuid(),
                    c.Scalar<long>(null, "SELECT count(*) FROM IndexDocuments"),
                    c.Scalar<long>(null, "SELECT count(*) FROM LibraryItems"));
            },
            cancellationToken);

    public Task BeginRebuildAsync(CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => SearchIndexWriter.BeginRebuild(c, tx), cancellationToken);

    public Task<Guid?> IndexBatchAsync(Guid? after, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.WriteAsync((c, tx) => SearchIndexWriter.IndexBatch(c, tx, after, limit, _clock), cancellationToken);
    }

    public Task<long?> BackfillTrigramBatchAsync(long afterDoc, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return _db.WriteAsync((c, tx) => SearchIndexWriter.BackfillTrigramBatch(c, tx, afterDoc, limit), cancellationToken);
    }

    public Task CompleteAsync(CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => SearchIndexWriter.CompleteRebuild(c, tx), cancellationToken);

    /// <summary>
    /// Converts free text into a safe FTS5 expression: each term becomes a quoted, prefix-matched
    /// phrase, combined with implicit AND. FTS operators typed by the user (OR, NEAR, *, ^, :, -, quotes)
    /// are therefore treated as plain text. Returns null when nothing searchable remains.
    /// </summary>
    internal static string? BuildMatchExpression(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var normalized = SearchText.Normalize(text.Length > SearchRequest.MaxTextLength ? text[..SearchRequest.MaxTextLength] : text);
        var terms = new List<string>();
        foreach (var raw in normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            // Keep only letters and digits: the tokenizer would split on everything else anyway,
            // and this guarantees no quote or operator survives.
            var sb = new StringBuilder(raw.Length);
            foreach (var ch in raw)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
                }
                else if (sb.Length > 0 && sb[^1] != ' ')
                {
                    sb.Append(' ');
                }
            }

            foreach (var part in sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                terms.Add("\"" + part + "\"*");
                if (terms.Count == SearchRequest.MaxTerms)
                {
                    return string.Join(' ', terms);
                }
            }
        }

        return terms.Count == 0 ? null : string.Join(' ', terms);
    }
}
