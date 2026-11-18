using System.Globalization;
using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Translates an <see cref="ItemQuery"/> into one parameterized SQL statement. User-provided values are
/// always bound as parameters; the only literals spliced into the SQL are the constant extension lists of
/// <see cref="FileKinds"/> and fixed column names.
/// </summary>
internal sealed class ItemQuerySql
{
    // bm25 column weights: name, extension, path, description, tags, collections, content.
    public const string RankExpression = "bm25(ItemSearch, 10.0, 4.0, 1.0, 2.0, 3.0, 2.0, 1.0)";

    private readonly ItemQuery _query;
    private readonly DateTimeOffset _now;
    private readonly ItemQueryContext _context;
    private readonly List<(string, object?)> _parameters = [];
    private readonly string? _match;
    private readonly string? _needle;

    private ItemQuerySql(ItemQuery query, DateTimeOffset now, ItemQueryContext context)
    {
        _query = query;
        _now = now;
        _context = context;
        _match = SqliteCatalogSearch.BuildMatchExpression(query.Text);
        _needle = NameNeedle(query.Text);
        EffectiveSort = query.Sort == ItemSortField.Relevance && !HasText ? ItemSortField.Name : query.Sort;
    }

    public bool HasText => _match is not null || _needle is not null;

    /// <summary>Relevance without text falls back to name order.</summary>
    public ItemSortField EffectiveSort { get; }

    public IReadOnlyList<(string, object?)> Parameters => _parameters;

    /// <param name="context">Database facts (trigram state, smart collection filters); <see cref="ItemQueryContext.None"/> when unknown.</param>
    public static ItemQuerySql Create(ItemQuery query, DateTimeOffset now, ItemQueryContext? context = null)
    {
        Validate(query);
        return new ItemQuerySql(query, now, context ?? ItemQueryContext.None);
    }

    /// <summary>Throws <see cref="ArgumentException"/> for contradictory or out-of-range filters.</summary>
    public static void Validate(ItemQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!Enum.IsDefined(query.Sort))
        {
            throw new ArgumentException("Unknown sort field.", nameof(query));
        }

        if (query.Kind is { } kind && !Enum.IsDefined(kind))
        {
            throw new ArgumentException("Unknown file kind.", nameof(query));
        }

        if (query.Storage is < StoragePresence.None or > StoragePresence.Both)
        {
            throw new ArgumentException("Unknown storage filter.", nameof(query));
        }

        if (query.MinSizeBytes < 0 || query.MaxSizeBytes < 0)
        {
            throw new ArgumentException("Size bounds cannot be negative.", nameof(query));
        }

        if (query.MinSizeBytes is { } min && query.MaxSizeBytes is { } max && min >= max)
        {
            throw new ArgumentException("The minimum size must be smaller than the maximum size.", nameof(query));
        }

        if (query.AddedFromUtc is { } from && query.AddedBeforeUtc is { } before && from >= before)
        {
            throw new ArgumentException("The start date must be before the end date.", nameof(query));
        }

        if (query.AddedWithinDays is < 1 or > ItemQuery.MaxAddedWithinDays)
        {
            throw new ArgumentException($"Days must be 1-{ItemQuery.MaxAddedWithinDays}.", nameof(query));
        }

        query.Where?.Validate();
    }

    /// <summary>
    /// True for a count of the active items of one referenced folder and nothing else (the Library header of a folder view):
    /// answered from the covering index IX_FileLocations_SourceItem (migration 0006) as "the folder's items minus its trashed
    /// items" — the same number, without looking up every member row (measured 880 ms → 100 ms at 1M items).
    /// </summary>
    public bool IsFolderOnlyCount =>
        _query.SourceId is not null && !_query.Trashed && !HasText && _query.Where is null && _query.TagId is null
        && _query.CollectionId is null && _query.Storage == StoragePresence.None && !_query.FavoritesOnly && _query.Kind is null
        && _query.MinSizeBytes is null && _query.MaxSizeBytes is null && _query.AddedFromUtc is null && _query.AddedBeforeUtc is null
        && _query.AddedWithinDays is null;

    public string FolderCountSql()
    {
        _parameters.Add(("$src", _query.SourceId!.Value.ToDb()));
        return """
            SELECT (SELECT count(DISTINCT item_id) FROM FileLocations INDEXED BY IX_FileLocations_SourceItem WHERE source_id = $src AND kind = 2)
                 - (SELECT count(DISTINCT fl.item_id) FROM LibraryItems i INDEXED BY IX_LibraryItems_Name
                    CROSS JOIN FileLocations fl ON fl.item_id = i.id
                    WHERE i.trashed_utc IS NOT NULL AND fl.kind = 2 AND fl.source_id = $src)
            """;
    }

    /// <summary>SQL column (or expression) that the effective sort orders by.</summary>
    public string SortExpression => EffectiveSort switch
    {
        ItemSortField.Name => "i.sort_name",
        ItemSortField.Added => "i.added_utc",
        ItemSortField.Size => "i.size_bytes",
        ItemSortField.Relevance => "coalesce(h.rank, 0.0)",
        _ => throw new ArgumentOutOfRangeException(nameof(EffectiveSort)),
    };

    /// <summary>
    /// <c>[WITH ...] SELECT {select} FROM [m CROSS JOIN] LibraryItems i [LEFT JOIN h] WHERE {filters}</c>.
    /// Further conditions can be appended with " AND ...". <paramref name="forCount"/> selects the shapes that are cheapest
    /// when every match is visited (no rank, membership-driven filters); the rows are the same.
    /// </summary>
    public StringBuilder Build(string select, bool forCount = false)
    {
        var sql = new StringBuilder();
        var scoped = _query.CollectionId is not null && _query.IncludeSubcollections;
        var trash = _query.Trashed ? "trashed_utc IS NOT NULL" : "trashed_utc IS NULL";
        var ctes = new List<string>(3);
        if (scoped)
        {
            ctes.Add("""
                scope(id) AS (
                    SELECT $col
                    UNION
                    SELECT c.id FROM Collections c JOIN scope s ON c.parent_id = s.id
                )
                """);
        }

        if (HasText)
        {
            // Phase 8: text search starts from the matching items instead of testing every catalog row.
            //   h = full-text hits with their bm25 rank (materialized once);
            //   m = h ∪ names containing the text, found by scanning the covering name index only (no table rows).
            // The catalog rows are then read by primary key for the matches alone. Results are identical to the earlier
            // "every item LEFT JOIN hits WHERE hit OR instr(name)" form (QueryEquivalenceTests compare both on every build).
            if (_match is not null)
            {
                // bm25 is computed only when the page is ordered by it (not for counts or other sort orders).
                var rank = !forCount && EffectiveSort == ItemSortField.Relevance ? RankExpression : "0.0";
                ctes.Add(string.Create(CultureInfo.InvariantCulture, $"""
                    h(item_id, rank) AS MATERIALIZED (
                        SELECT d.item_id, {rank}
                        FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid
                        WHERE ItemSearch MATCH $q
                    )
                    """));
                _parameters.Add(("$q", _match));
            }

            // Phase 12 (ADR-087): when the trigram table is complete and the text has 3+ characters, the names containing it
            // come from a trigram phrase match (exactly instr(sort_name, needle) > 0, since both are upper-invariant) instead
            // of scanning the name index. Trashed items are removed by the outer WHERE either way.
            var phrase = _context.TrigramReady && _needle is not null ? TrigramPhrase(_needle) : null;
            var names = phrase is not null
                ? "SELECT d.item_id FROM ItemNameTrigram JOIN IndexDocuments d ON d.doc_id = ItemNameTrigram.rowid WHERE ItemNameTrigram MATCH $tri"
                : $"SELECT id FROM LibraryItems INDEXED BY IX_LibraryItems_Name WHERE {trash} AND instr(sort_name, $needle) > 0";
            ctes.Add(string.Create(CultureInfo.InvariantCulture, $"""
                m(id) AS MATERIALIZED (
                    {(_match is not null ? "SELECT item_id FROM h UNION " : string.Empty)}{names}
                )
                """));
            if (phrase is not null)
            {
                _parameters.Add(("$tri", phrase));
            }
            else
            {
                _parameters.Add(("$needle", _needle));
            }
        }

        // A count without text visits every match, so it starts from the membership rows of one membership filter (tag,
        // else collection, else folder) and looks each item up, instead of testing every catalog row (Phase 8: a
        // collection count at 1,000,000 items took 2.9 s that way). A page keeps walking its sort index (it stops after one
        // page). The driving filter's condition is then implied by m; the others stay EXISTS tests. Same rows either way.
        var driver = Driver.None;
        if (forCount && !HasText)
        {
            if (_query.TagId is not null)
            {
                driver = Driver.Tag;
                ctes.Add("m(id) AS MATERIALIZED (SELECT item_id FROM ItemTags INDEXED BY IX_ItemTags_Tag WHERE tag_id = $tag)");
            }
            else if (_query.CollectionId is not null)
            {
                driver = Driver.Collection;
                ctes.Add(scoped
                    // scope as the outer loop: one primary-key range per collection (an IN list made SQLite scan every membership).
                    ? "m(id) AS MATERIALIZED (SELECT DISTINCT ci.item_id FROM scope s CROSS JOIN CollectionItems ci WHERE ci.collection_id = s.id)"
                    : "m(id) AS MATERIALIZED (SELECT item_id FROM CollectionItems WHERE collection_id = $col)");
            }
            else if (_query.SourceId is not null)
            {
                driver = Driver.Source;
                // Covering index (migration 0006): item ids in order, without reading the location rows.
                ctes.Add("m(id) AS MATERIALIZED (SELECT DISTINCT item_id FROM FileLocations INDEXED BY IX_FileLocations_SourceItem WHERE source_id = $src AND kind = 2)");
            }
        }

        // Phase 12: conditions without search-box text whose top level requires a full-text or trigram match start from those
        // matches, exactly like search-box text (Phase 8): a rare content word no longer walks every catalog row. The whole
        // condition is still applied by the WHERE clause, so the rows are the same (CompoundSearchTests).
        if (!HasText && driver == Driver.None && _query.Where is { } conditions && DriverSql(conditions) is { } driverSql)
        {
            driver = Driver.Expression;
            ctes.Add("m(id) AS MATERIALIZED (" + driverSql + ")");
        }

        if (ctes.Count > 0)
        {
            sql.Append(scoped ? "WITH RECURSIVE " : "WITH ").AppendJoin(",\n", ctes).Append('\n');
        }

        sql.Append("SELECT ").Append(select);
        if (HasText)
        {
            // CROSS JOIN keeps m as the outer loop (SQLite never reorders a CROSS JOIN).
            sql.Append(" FROM m CROSS JOIN LibraryItems i");
            // Only a relevance-ordered page needs the rank; otherwise m alone already holds exactly the matching items.
            if (!forCount && EffectiveSort == ItemSortField.Relevance)
            {
                // Name-only text match: every hit ranks equally (0), so order falls back to the id.
                sql.Append(_match is not null
                    ? " LEFT JOIN h ON h.item_id = i.id"
                    : " LEFT JOIN (SELECT NULL AS item_id, NULL AS rank) h ON 0");
            }

            sql.Append(" WHERE i.id = m.id AND i.").Append(trash);
        }
        else if (driver != Driver.None)
        {
            sql.Append(" FROM m CROSS JOIN LibraryItems i WHERE i.id = m.id AND i.").Append(trash);
        }
        else
        {
            sql.Append(" FROM LibraryItems i WHERE i.").Append(trash);
        }

        if (_query.Storage != StoragePresence.None)
        {
            // Same rows as "(storage_presence & $sp) = $sp" (values are 0-3, CHECK constraint), written as a value list so
            // IX_LibraryItems_Presence (migration 0005) can serve it. Both = 3 has a single value.
            if (_query.Storage == StoragePresence.Both)
            {
                sql.Append(" AND i.storage_presence = 3");
            }
            else
            {
                sql.Append(" AND i.storage_presence IN ($sp, 3)");
                _parameters.Add(("$sp", (int)_query.Storage));
            }
        }

        if (_query.FavoritesOnly)
        {
            sql.Append(" AND i.is_favorite = 1");
        }

        // Membership filters (the one driving m, if any, is already applied).
        if (_query.CollectionId is { } collectionId)
        {
            if (driver != Driver.Collection)
            {
                sql.Append(scoped
                    ? " AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id IN (SELECT id FROM scope))"
                    : " AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id = $col)");
            }

            _parameters.Add(("$col", collectionId.ToDb()));
        }

        if (_query.TagId is { } tagId)
        {
            if (driver != Driver.Tag)
            {
                sql.Append(" AND EXISTS (SELECT 1 FROM ItemTags it WHERE it.item_id = i.id AND it.tag_id = $tag)");
            }

            _parameters.Add(("$tag", tagId.ToDb()));
        }

        if (_query.SourceId is { } sourceId)
        {
            if (driver != Driver.Source)
            {
                // "+fl.source_id" keeps SQLite from probing by source (every location of the folder, once per item —
                // quadratic, measured 10 s for 10,000 items in Phase 8); the item's own locations come from IX_FileLocations_Item.
                sql.Append(" AND EXISTS (SELECT 1 FROM FileLocations fl WHERE fl.item_id = i.id AND fl.kind = 2 AND +fl.source_id = $src)");
            }

            _parameters.Add(("$src", sourceId.ToDb()));
        }

        if (_query.Kind is { } kind)
        {
            sql.Append(kind == FileKind.Other
                ? $" AND i.extension NOT IN ({ExtensionList(FileKinds.AllKnownExtensions)})"
                : $" AND i.extension IN ({ExtensionList(FileKinds.ExtensionsOf(kind))})");
        }

        if (_query.MinSizeBytes is { } minSize)
        {
            sql.Append(" AND i.size_bytes >= $minsize");
            _parameters.Add(("$minsize", minSize));
        }

        if (_query.MaxSizeBytes is { } maxSize)
        {
            sql.Append(" AND i.size_bytes < $maxsize");
            _parameters.Add(("$maxsize", maxSize));
        }

        var from = _query.AddedFromUtc;
        if (_query.AddedWithinDays is { } days)
        {
            var relative = _now.AddDays(-days);
            from = from is null || relative > from ? relative : from;
        }

        if (from is { } fromUtc)
        {
            sql.Append(" AND i.added_utc >= $from");
            _parameters.Add(("$from", fromUtc.ToDb()));
        }

        if (_query.AddedBeforeUtc is { } beforeUtc)
        {
            sql.Append(" AND i.added_utc < $before");
            _parameters.Add(("$before", beforeUtc.ToDb()));
        }

        if (_query.Where is { } where)
        {
            // Phase 12: compound conditions, one parenthesized predicate (ADR-086). Parameters are named $w0, $w1, ...
            sql.Append(" AND ").Append(SearchExpressionSql.Compile(where, _context, _now, (n, v) => _parameters.Add((n, v))));
        }

        return sql;
    }

    /// <summary>
    /// The needle as an FTS5 trigram phrase ("…", inner quotes doubled), or null when it has fewer than three characters
    /// (a trigram index cannot answer those; the name-index scan does).
    /// </summary>
    internal static string? TrigramPhrase(string needle)
    {
        var runes = 0;
        foreach (var _ in needle.EnumerateRunes())
        {
            runes++;
        }

        // A NUL would end the FTS5 query string early (SQLite reads it as a C string): such text keeps the name-index scan.
        return runes < 3 || needle.Contains('\0', StringComparison.Ordinal) ? null : "\"" + needle.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public void AddParameter(string name, object? value) => _parameters.Add((name, value));

    /// <summary>
    /// The text as an upper-case substring of <c>sort_name</c> (which is <c>ToUpperInvariant</c> of the name).
    /// Catches names the tokenizer splits differently (for example "rapor" inside "yillikrapor2026").
    /// </summary>
    internal static string? NameNeedle(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed.Length > SearchRequest.MaxTextLength)
        {
            trimmed = trimmed[..SearchRequest.MaxTextLength];
        }

        return CatalogWriter.SortKey(trimmed);
    }

    private enum Driver
    {
        None,
        Tag,
        Collection,
        Source,
        Expression,
    }

    /// <summary>
    /// The candidate set of a top-level AND part of <paramref name="where"/> that every match must satisfy and that an index answers:
    /// a content/description term (full-text column match), a text term (full-text ∪ name) or, with a complete trigram table, a name
    /// term of 3+ characters. Null when there is none (the page then walks its sort index as before).
    /// </summary>
    private string? DriverSql(Domain.Search.SearchExpression where)
    {
        var parts = where.Kind switch
        {
            Domain.Search.SearchExpressionKind.Term => [where],
            Domain.Search.SearchExpressionKind.All => where.Children,
            _ => [],
        };
        // Phase 13: the top-level media terms together (a range is two terms; each half alone matches far more rows) drive the query
        // like a full-text match when their combined match set is small (index-bounded count, SearchExpressionSql.SmallMediaSet).
        var media = parts.Where(p => p.Term is { } m && SearchExpressionSql.IsMedia(m) && !SearchExpressionSql.IsPending(m)).Select(p => p.Term!).ToArray();
        if (media.Length > 0 && _context.IsSmallMediaSet(media, _now))
        {
            return "SELECT m.item_id FROM MediaInfo m WHERE " + string.Join(" AND ", media.Select(t => "(" + SearchExpressionSql.MediaCondition(t, _now, value =>
            {
                var name = "$dx" + _parameters.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                _parameters.Add((name, value));
                return name;
            }) + ")"));
        }

        foreach (var part in parts)
        {
            if (part.Term is not { } t)
            {
                continue;
            }

            if (SearchExpressionSql.IsPending(t) && _context.IsSmallMediaSet(t, _now))
            {
                return SearchExpressionSql.PendingSet();
            }

            switch (t.Field)
            {
                case Domain.Search.SearchField.Content or Domain.Search.SearchField.Description when SqliteCatalogSearch.BuildMatchExpression(t.Text) is { } terms:
                    var p = "$dm";
                    _parameters.Add((p, (t.Field == Domain.Search.SearchField.Content ? "content" : "description") + " : (" + terms + ")"));
                    return $"SELECT d.item_id FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid WHERE ItemSearch MATCH {p}";
                case Domain.Search.SearchField.Name when _context.TrigramReady && NameNeedle(t.Text) is { } needle && TrigramPhrase(needle) is { } phrase:
                    _parameters.Add(("$dn", phrase));
                    return "SELECT d.item_id FROM ItemNameTrigram JOIN IndexDocuments d ON d.doc_id = ItemNameTrigram.rowid WHERE ItemNameTrigram MATCH $dn";
                case Domain.Search.SearchField.Text when SqliteCatalogSearch.BuildMatchExpression(t.Text) is { } match && NameNeedle(t.Text) is { } textNeedle
                    && _context.TrigramReady && TrigramPhrase(textNeedle) is { } textPhrase:
                    _parameters.Add(("$dt", match));
                    _parameters.Add(("$dp", textPhrase));
                    return "SELECT d.item_id FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid WHERE ItemSearch MATCH $dt " +
                        "UNION SELECT d.item_id FROM ItemNameTrigram JOIN IndexDocuments d ON d.doc_id = ItemNameTrigram.rowid WHERE ItemNameTrigram MATCH $dp";
            }
        }

        return null;
    }

    internal static string ExtensionList(IEnumerable<string> extensions) =>
        string.Join(", ", extensions.Select(e => "'" + e + "'"));
}
