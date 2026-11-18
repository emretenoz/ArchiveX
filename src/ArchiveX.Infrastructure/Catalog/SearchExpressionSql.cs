using System.Globalization;
using System.Text;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>What a collection id refers to when a search is compiled.</summary>
internal sealed record CollectionTarget(bool IsSmart, string? FilterJson);

/// <summary>
/// Facts the compiler needs from the open connection: whether the trigram table may be used and what a referenced
/// collection is (manual, smart with its stored filter, or gone).
/// </summary>
internal sealed class ItemQueryContext(bool trigramReady, Func<Guid, CollectionTarget?> collections, Func<IReadOnlyList<SearchTerm>, DateTimeOffset, long>? mediaMatches = null)
{
    private readonly Dictionary<string, bool> _small = new(StringComparer.Ordinal);

    /// <summary>No database facts: trigram off, every collection treated as manual. Used where no connection exists.</summary>
    public static ItemQueryContext None { get; } = new(false, _ => new CollectionTarget(false, null));

    public bool TrigramReady { get; } = trigramReady;

    public CollectionTarget? Collection(Guid id) => collections(id);

    /// <summary>
    /// Phase 13: whether a media term matches at most <see cref="SearchExpressionSql.SmallMediaSet"/> rows, counted with an
    /// index-bounded <c>LIMIT</c> (cached per term for this query). Without a connection: false (the per-row probe form).
    /// </summary>
    public bool IsSmallMediaSet(SearchTerm term, DateTimeOffset now) => IsSmallMediaSet([term], now);

    /// <summary>The same for the conjunction of several media terms (a range written as two conditions, for example).</summary>
    public bool IsSmallMediaSet(IReadOnlyList<SearchTerm> terms, DateTimeOffset now)
    {
        if (mediaMatches is null)
        {
            return false;
        }

        var key = string.Join((char)10, terms.Select(t => t.ToString()));
        if (!_small.TryGetValue(key, out var small))
        {
            _small[key] = small = mediaMatches(terms, now) <= SearchExpressionSql.SmallMediaSet;
        }

        return small;
    }

    public static ItemQueryContext Load(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        var ready = SearchIndexWriter.TrigramReady(connection, transaction);
        return new ItemQueryContext(ready, id =>
        {
            using var command = connection.Command(transaction, "SELECT is_smart, smart_query_json FROM Collections WHERE id = $id", ("$id", id.ToDb()));
            using var reader = command.ExecuteReader();
            return reader.Read() ? new CollectionTarget(reader.GetInt64(0) == 1, reader.GetNullableString(1)) : null;
        }, (terms, now) =>
        {
            var parameters = new List<(string Name, object? Value)>();
            string Parameter(object? value)
            {
                var name = "$e" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                parameters.Add((name, value));
                return name;
            }

            var set = terms.Count == 1 && SearchExpressionSql.IsPending(terms[0])
                ? SearchExpressionSql.PendingSet()
                : "SELECT m.item_id FROM MediaInfo m WHERE " + string.Join(" AND ", terms.Select(t => "(" + SearchExpressionSql.MediaCondition(t, now, Parameter) + ")"));
            using var command = connection.Command(transaction, "SELECT count(*) FROM (" + set + " LIMIT " + (SearchExpressionSql.SmallMediaSet + 1).ToString(CultureInfo.InvariantCulture) + ")",
                [.. parameters]);
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        });
    }
}

/// <summary>
/// Compiles a <see cref="SearchExpression"/> into one boolean SQL predicate over the catalog row <c>i</c> (ADR-086).
/// Every value is a bound parameter; the only text spliced into the SQL is fixed column names, operators and the constant
/// extension lists of <see cref="FileKinds"/>. Full-text conditions use the same sanitized match expression as the search
/// box (letters and digits only, every term quoted), so no FTS operator can be injected.
/// <para>
/// A reference to a smart collection is replaced by that collection's own filter (recursively, at most
/// <see cref="MaxSmartDepth"/> levels); a cycle, an unreadable filter or a deleted collection matches nothing.
/// </para>
/// </summary>
internal sealed class SearchExpressionSql
{
    public const int MaxSmartDepth = 4;

    private readonly ItemQueryContext _context;
    private readonly DateTimeOffset _now;
    private readonly Action<string, object?> _addParameter;
    private int _next;

    private SearchExpressionSql(ItemQueryContext context, DateTimeOffset now, Action<string, object?> addParameter, int firstParameter)
    {
        _context = context;
        _now = now;
        _addParameter = addParameter;
        _next = firstParameter;
    }

    /// <summary>Number of parameters created (so a caller can continue numbering).</summary>
    public int ParameterCount => _next;

    public static string Compile(SearchExpression expression, ItemQueryContext context, DateTimeOffset now, Action<string, object?> addParameter)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var compiler = new SearchExpressionSql(context, now, addParameter, 0);
        var sb = new StringBuilder();
        compiler.Write(sb, expression, []);
        return sb.ToString();
    }

    private string Parameter(object? value)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"$w{_next++}");
        _addParameter(name, value);
        return name;
    }

    private void Write(StringBuilder sb, SearchExpression e, HashSet<Guid> smartPath)
    {
        switch (e.Kind)
        {
            case SearchExpressionKind.Term:
                WriteTerm(sb, e.Term!, smartPath);
                return;
            case SearchExpressionKind.Not:
                sb.Append("(NOT ");
                Write(sb, e.Children[0], smartPath);
                sb.Append(')');
                return;
            case SearchExpressionKind.All or SearchExpressionKind.Any:
                if (e.Children.Count == 0)
                {
                    sb.Append(e.Kind == SearchExpressionKind.All ? "1" : "0");
                    return;
                }

                sb.Append('(');
                for (var i = 0; i < e.Children.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(e.Kind == SearchExpressionKind.All ? " AND " : " OR ");
                    }

                    Write(sb, e.Children[i], smartPath);
                }

                sb.Append(')');
                return;
            default:
                throw new ArgumentException("Unknown expression kind.", nameof(e));
        }
    }

    private void WriteTerm(StringBuilder sb, SearchTerm t, HashSet<Guid> smartPath)
    {
        switch (t.Field)
        {
            case SearchField.Text:
                var match = SqliteCatalogSearch.BuildMatchExpression(t.Text);
                var needle = ItemQuerySql.NameNeedle(t.Text);
                if (match is null)
                {
                    WriteNameContains(sb, needle);
                    return;
                }

                sb.Append("(i.id IN (SELECT d.item_id FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid WHERE ItemSearch MATCH ")
                    .Append(Parameter(match)).Append(") OR ");
                WriteNameContains(sb, needle);
                sb.Append(')');
                return;
            case SearchField.Name:
                WriteNameContains(sb, ItemQuerySql.NameNeedle(t.Text));
                return;
            case SearchField.Content or SearchField.Description:
                var column = SqliteCatalogSearch.BuildMatchExpression(t.Text) is { } terms
                    ? (t.Field == SearchField.Content ? "content" : "description") + " : (" + terms + ")"
                    : null;
                if (column is null)
                {
                    sb.Append('0');
                    return;
                }

                sb.Append("i.id IN (SELECT d.item_id FROM ItemSearch JOIN IndexDocuments d ON d.doc_id = ItemSearch.rowid WHERE ItemSearch MATCH ")
                    .Append(Parameter(column)).Append(')');
                return;
            case SearchField.Path:
                // One pass over the referenced copies, materialized once (a per-item EXISTS read every copy row per catalog row: 7.8 s at 1M).
                // The partial path-key index is scanned (keys only); the location row is read for matches alone.
                sb.Append("i.id IN (SELECT fl.item_id FROM FileLocations fl INDEXED BY UX_FileLocations_PathKey WHERE fl.kind = 2 AND instr(fl.path_key, ")
                    .Append(Parameter(PathNeedle(t.Text))).Append(") > 0)");
                return;
            case SearchField.Extension:
                sb.Append("i.extension = ").Append(Parameter(t.Text));
                return;
            case SearchField.Kind:
                var kind = (FileKind)(t.Number ?? 0);
                sb.Append(kind == FileKind.Other
                    ? $"i.extension NOT IN ({ItemQuerySql.ExtensionList(FileKinds.AllKnownExtensions)})"
                    : $"i.extension IN ({ItemQuerySql.ExtensionList(FileKinds.ExtensionsOf(kind))})");
                return;
            case SearchField.Size:
                sb.Append("i.size_bytes ").Append(Operator(t.Comparison)).Append(' ').Append(Parameter(t.Number));
                return;
            case SearchField.Added:
                if (t.Comparison == SearchComparison.WithinDays)
                {
                    sb.Append("i.added_utc >= ").Append(Parameter(_now.AddDays(-(t.Number ?? 0)).ToDb()));
                    return;
                }

                sb.Append("i.added_utc ").Append(Operator(t.Comparison)).Append(' ').Append(Parameter(t.Number));
                return;
            case SearchField.Tag:
                sb.Append("EXISTS (SELECT 1 FROM ItemTags it WHERE it.item_id = i.id AND it.tag_id = ").Append(Parameter(t.Id?.ToDb())).Append(')');
                return;
            case SearchField.Source:
                // "+fl.source_id": probe the item's own locations, never every location of the folder (ADR-062).
                sb.Append("EXISTS (SELECT 1 FROM FileLocations fl WHERE fl.item_id = i.id AND fl.kind = 2 AND +fl.source_id = ").Append(Parameter(t.Id?.ToDb())).Append(')');
                return;
            case SearchField.Collection:
                WriteCollection(sb, t, smartPath);
                return;
            case SearchField.Storage:
                if (t.Number == (long)StoragePresence.Both)
                {
                    sb.Append("i.storage_presence = 3");
                }
                else
                {
                    sb.Append("i.storage_presence IN (").Append(Parameter(t.Number)).Append(", 3)");
                }

                return;
            case SearchField.Favorite:
                sb.Append("i.is_favorite = ").Append(Parameter(t.Number));
                return;
            case SearchField.Availability:
                sb.Append("i.availability = ").Append(Parameter(t.Number));
                return;
            case SearchField.Width or SearchField.Height or SearchField.Duration or SearchField.FrameRate
                or SearchField.Orientation or SearchField.Taken or SearchField.Camera or SearchField.Artist or SearchField.Album
                or SearchField.Genre or SearchField.Codec or SearchField.Location or SearchField.VisuallySimilar or SearchField.Burst
                or SearchField.MediaState:
                WriteMedia(sb, t);
                return;
            default:
                throw new ArgumentException("Unknown search field.", nameof(t));
        }
    }

    private void WriteCollection(StringBuilder sb, SearchTerm t, HashSet<Guid> smartPath)
    {
        var id = t.Id ?? Guid.Empty;
        var target = _context.Collection(id);
        if (target is { IsSmart: true })
        {
            // Its members are whatever its own filter matches (subcollections do not apply: a smart collection has no members).
            if (smartPath.Count >= MaxSmartDepth || smartPath.Contains(id) || target.FilterJson is null)
            {
                sb.Append('0');
                return;
            }

            ItemQuery filter;
            try
            {
                filter = SmartFilterJson.Deserialize(target.FilterJson);
            }
            catch (FormatException)
            {
                sb.Append('0');
                return;
            }

            var inner = ItemQueryExpression.FromFilters(filter);
            if (inner is null)
            {
                sb.Append('1');
                return;
            }

            smartPath.Add(id);
            Write(sb, inner, smartPath);
            smartPath.Remove(id);
            return;
        }

        // A manual collection, or a deleted one (no member rows: matches nothing).
        if (t.IncludeDescendants)
        {
            sb.Append("EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id IN (")
                .Append("WITH RECURSIVE sc(id) AS (SELECT ").Append(Parameter(id.ToDb()))
                .Append(" UNION SELECT c.id FROM Collections c JOIN sc ON c.parent_id = sc.id) SELECT id FROM sc))");
        }
        else
        {
            sb.Append("EXISTS (SELECT 1 FROM CollectionItems ci WHERE ci.item_id = i.id AND ci.collection_id = ").Append(Parameter(id.ToDb())).Append(')');
        }
    }

    /// <summary>
    /// Phase 13 media conditions (ADR-091): one pass over <c>MediaInfo</c> materialized once (<c>i.id IN (...)</c>), served by the
    /// partial indexes on width, height, duration and capture time; text conditions compare upper-invariant key columns. An item
    /// without a media record matches none of them, except "media: pending" (a media-type item with no record yet).
    /// </summary>
    private void WriteMedia(StringBuilder sb, SearchTerm t)
    {
        // Small match sets (≤ SmallMediaSet rows, measured by an index-bounded count) are materialized once; larger ones are
        // probed per catalog row through MediaInfo's primary key, which finds a page of common matches after a few rows and never
        // builds a large temporary id list (that list spilled to disk at 1M items: 5–20 s). docs/PERFORMANCE.md §16.
        var small = _context.IsSmallMediaSet(t, _now);
        if (IsPending(t))
        {
            sb.Append(small
                ? "i.id IN (" + PendingSet() + ")"
                : "(i.extension IN (" + SqliteMediaCatalog.MediaExtensionList + ") AND NOT EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = i.id))");
            return;
        }

        var condition = MediaCondition(t, _now, Parameter);
        sb.Append(small
            ? "i.id IN (SELECT m.item_id FROM MediaInfo m WHERE " + condition + ")"
            : "EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = i.id AND " + condition + ")");
    }

    /// <summary>At most this many matching media rows are materialized as an id set (also the driver-set limit).</summary>
    internal const int SmallMediaSet = 5_000;

    internal static bool IsMedia(SearchTerm t) => t.Field is SearchField.Width or SearchField.Height or SearchField.Duration or SearchField.FrameRate
        or SearchField.Orientation or SearchField.Taken or SearchField.Camera or SearchField.Artist or SearchField.Album or SearchField.Genre
        or SearchField.Codec or SearchField.Location or SearchField.VisuallySimilar or SearchField.Burst or SearchField.MediaState;

    internal static bool IsPending(SearchTerm t) =>
        t.Field == SearchField.MediaState && t.Number == (long)Domain.Media.MediaAnalysisState.NotAnalyzed;

    /// <summary>Ids of active media-type items without a media record (no parameters).</summary>
    internal static string PendingSet() =>
        "SELECT p.id FROM LibraryItems p WHERE p.trashed_utc IS NULL AND p.extension IN (" + SqliteMediaCatalog.MediaExtensionList
        + ") AND NOT EXISTS (SELECT 1 FROM MediaInfo m WHERE m.item_id = p.id)";

    /// <summary>The predicate over a MediaInfo row <c>m</c> for a media term (not "pending"); values through <paramref name="parameter"/>.</summary>
    internal static string MediaCondition(SearchTerm t, DateTimeOffset now, Func<object?, string> parameter)
    {
        switch (t.Field)
        {
            case SearchField.Width or SearchField.Height or SearchField.Duration:
                var column = t.Field switch { SearchField.Width => "m.width", SearchField.Height => "m.height", _ => "m.duration_ms" };
                return column + " " + Operator(t.Comparison) + " " + parameter(t.Number);
            case SearchField.FrameRate:
                // "fps:30" means a rounded 30 (29.97 counts); comparisons use the exact rate.
                return (t.Comparison == SearchComparison.Equals ? "round(m.frame_rate) = " : "m.frame_rate " + Operator(t.Comparison) + " ") + parameter(t.Number);
            case SearchField.Orientation:
                return "m.width IS NOT NULL AND m.height IS NOT NULL AND " + (Domain.Media.MediaOrientation)(t.Number ?? 0) switch
                {
                    Domain.Media.MediaOrientation.Landscape => "m.width > m.height",
                    Domain.Media.MediaOrientation.Portrait => "m.width < m.height",
                    _ => "m.width = m.height",
                };
            case SearchField.Taken when t.Comparison == SearchComparison.WithinDays:
                // Camera clock values are wall-clock times: compare with the local wall clock now.
                var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).DateTime;
                return "m.taken_local >= " + parameter(SqliteMediaCatalog.WallClockMs(localNow.AddDays(-(t.Number ?? 0))));
            case SearchField.Taken:
                return "m.taken_local " + Operator(t.Comparison) + " " + parameter(t.Number);
            case SearchField.Camera or SearchField.Artist or SearchField.Album or SearchField.Genre or SearchField.Codec:
                var key = t.Field switch
                {
                    SearchField.Camera => "m.camera_key",
                    SearchField.Artist => "m.artist_key",
                    SearchField.Album => "m.album_key",
                    SearchField.Genre => "m.genre_key",
                    _ => "m.codec_key",
                };
                return "instr(" + key + ", " + parameter(SqliteMediaCatalog.Key(t.Text?.Trim()) ?? string.Empty) + ") > 0";
            case SearchField.Location:
                return "m.has_location = " + parameter(t.Number);
            case SearchField.VisuallySimilar:
                return t.Number == 1 ? "m.visual_group IS NOT NULL" : "m.visual_group IS NULL";
            case SearchField.Burst:
                return t.Number == 1 ? "m.burst_group IS NOT NULL" : "m.burst_group IS NULL";
            default:
                return "m.state = " + parameter(t.Number);
        }
    }

    /// <summary>"Name contains": the trigram table when it is complete and the needle has 3+ characters, else the name-index scan.</summary>
    private void WriteNameContains(StringBuilder sb, string? needle)
    {
        if (string.IsNullOrEmpty(needle))
        {
            sb.Append('0');
            return;
        }

        if (_context.TrigramReady && ItemQuerySql.TrigramPhrase(needle) is { } phrase)
        {
            sb.Append("i.id IN (SELECT d.item_id FROM ItemNameTrigram JOIN IndexDocuments d ON d.doc_id = ItemNameTrigram.rowid WHERE ItemNameTrigram MATCH ")
                .Append(Parameter(phrase)).Append(')');
            return;
        }

        sb.Append("instr(i.sort_name, ").Append(Parameter(needle)).Append(") > 0");
    }

    /// <summary>The text as a substring of <c>FileLocations.path_key</c> (upper-invariant, backslashes).</summary>
    internal static string PathNeedle(string? text) => (text ?? string.Empty).Trim().Replace('/', '\\').ToUpper(CultureInfo.InvariantCulture);

    private static string Operator(SearchComparison c) => c switch
    {
        SearchComparison.Less => "<",
        SearchComparison.LessOrEqual => "<=",
        SearchComparison.Greater => ">",
        SearchComparison.GreaterOrEqual => ">=",
        SearchComparison.Equals => "=",
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };
}
