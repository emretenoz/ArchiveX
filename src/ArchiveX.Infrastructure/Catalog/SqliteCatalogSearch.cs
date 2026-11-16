using System.Text;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

public sealed class SqliteCatalogSearch : ICatalogSearch
{
    public const int MaxLimit = 500;

    // bm25 column weights: name, extension, path, description, tags, collections, content.
    private const string RankExpression = "bm25(ItemSearch, 10.0, 4.0, 1.0, 2.0, 3.0, 2.0, 1.0)";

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

    public Task<int> RebuildIndexAsync(CancellationToken cancellationToken = default) =>
        _db.WriteAsync((c, tx) => SearchIndexWriter.RebuildAll(c, tx, _clock), cancellationToken);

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
