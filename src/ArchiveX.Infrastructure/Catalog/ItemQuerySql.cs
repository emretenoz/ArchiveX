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
    private readonly List<(string, object?)> _parameters = [];
    private readonly string? _match;
    private readonly string? _needle;

    private ItemQuerySql(ItemQuery query, DateTimeOffset now)
    {
        _query = query;
        _now = now;
        _match = SqliteCatalogSearch.BuildMatchExpression(query.Text);
        _needle = NameNeedle(query.Text);
        EffectiveSort = query.Sort == ItemSortField.Relevance && !HasText ? ItemSortField.Name : query.Sort;
    }

    public bool HasText => _match is not null || _needle is not null;

    /// <summary>Relevance without text falls back to name order.</summary>
    public ItemSortField EffectiveSort { get; }

    public IReadOnlyList<(string, object?)> Parameters => _parameters;

    public static ItemQuerySql Create(ItemQuery query, DateTimeOffset now)
    {
        Validate(query);
        return new ItemQuerySql(query, now);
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
    /// <c>[WITH ...] SELECT {select} FROM LibraryItems i [LEFT JOIN hits h] WHERE {filters}</c>.
    /// Further conditions can be appended with " AND ...".
    /// </summary>
    public StringBuilder Build(string select)
    {
        var sql = new StringBuilder();
        var scoped = _query.CollectionId is not null && _query.IncludeSubcollections;
        if (scoped)
        {
            sql.Append("""
                WITH RECURSIVE scope(id) AS (
                    SELECT $col
                    UNION
                    SELECT c.id FROM Collections c JOIN scope s ON c.parent_id = s.id
                )

                """);
        }

        sql.Append("SELECT ").Append(select).Append(" FROM LibraryItems i");
        if (_match is not null)
        {
            sql.Append(CultureInfo.InvariantCulture, $"""
                 LEFT JOIN (
                    SELECT d.item_id AS item_id, {RankExpression} AS rank
                    FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid
                    WHERE ItemSearch MATCH $q
                ) h ON h.item_id = i.id
                """);
            _parameters.Add(("$q", _match));
        }
        else if (EffectiveSort == ItemSortField.Relevance)
        {
            // Name-only text match: every hit ranks equally (0), so order falls back to the id.
            sql.Append(" LEFT JOIN (SELECT NULL AS item_id, NULL AS rank) h ON 0");
        }

        sql.Append(" WHERE ").Append(_query.Trashed ? "i.trashed_utc IS NOT NULL" : "i.trashed_utc IS NULL");

        if (HasText)
        {
            var conditions = new List<string>(2);
            if (_match is not null)
            {
                conditions.Add("h.item_id IS NOT NULL");
            }

            if (_needle is not null)
            {
                conditions.Add("instr(i.sort_name, $needle) > 0");
                _parameters.Add(("$needle", _needle));
            }

            sql.Append(" AND (").Append(string.Join(" OR ", conditions)).Append(')');
        }

        if (_query.Storage != StoragePresence.None)
        {
            sql.Append(" AND (i.storage_presence & $sp) = $sp");
            _parameters.Add(("$sp", (int)_query.Storage));
        }

        if (_query.FavoritesOnly)
        {
            sql.Append(" AND i.is_favorite = 1");
        }

        if (_query.CollectionId is { } collectionId)
        {
            sql.Append(scoped
                ? " AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id IN (SELECT id FROM scope))"
                : " AND EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id = $col)");
            _parameters.Add(("$col", collectionId.ToDb()));
        }

        if (_query.TagId is { } tagId)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM ItemTags it WHERE it.item_id = i.id AND it.tag_id = $tag)");
            _parameters.Add(("$tag", tagId.ToDb()));
        }

        if (_query.SourceId is { } sourceId)
        {
            sql.Append(" AND EXISTS (SELECT 1 FROM FileLocations fl WHERE fl.item_id = i.id AND fl.kind = 2 AND fl.source_id = $src)");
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

        return sql;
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

    private static string ExtensionList(IEnumerable<string> extensions) =>
        string.Join(", ", extensions.Select(e => "'" + e + "'"));
}
