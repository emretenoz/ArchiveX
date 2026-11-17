using System.Text.Json;
using System.Text.Json.Serialization;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>
/// Persisted form of a smart collection's filter (<c>Collections.smart_query_json</c>).
/// Versioned and explicit so that renaming a C# property never changes stored data.
/// Paging, cursor and trash state are never stored.
/// <para>
/// Version 1 (Phase 4): the flat filters. Version 2 (Phase 12, ADR-086) adds <c>where</c>, the compound conditions as an
/// explicit tree (<c>all</c>/<c>any</c>/<c>not</c>/<c>term</c>) with pinned numeric field and comparison values. A filter
/// without compound conditions is still written as version 1, so it stays readable by earlier versions of ArchiveX.
/// </para>
/// </summary>
internal static class SmartFilterJson
{
    public const int CurrentVersion = 2;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 40, // SearchExpression.MaxDepth nodes plus the document; deeper JSON is refused while reading
    };

    /// <summary>The filter part of a query: paging and trash state removed.</summary>
    public static ItemQuery FilterOnly(ItemQuery query) => query with
    {
        Cursor = null,
        PageSize = ItemQuery.DefaultPageSize,
        Trashed = false,
        Text = string.IsNullOrWhiteSpace(query.Text) ? null : query.Text.Trim(),
    };

    public static string Serialize(ItemQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var f = FilterOnly(query);
        var document = new Document
        {
            Version = f.Where is null ? 1 : CurrentVersion,
            Text = f.Text,
            Storage = f.Storage == StoragePresence.None ? null : (int)f.Storage,
            FavoritesOnly = f.FavoritesOnly ? true : null,
            CollectionId = f.CollectionId,
            IncludeSubcollections = f.IncludeSubcollections ? true : null,
            TagId = f.TagId,
            SourceId = f.SourceId,
            Kind = f.Kind is { } k ? (int)k : null,
            MinSizeBytes = f.MinSizeBytes,
            MaxSizeBytes = f.MaxSizeBytes,
            AddedFromUtc = f.AddedFromUtc?.ToUnixTimeMilliseconds(),
            AddedBeforeUtc = f.AddedBeforeUtc?.ToUnixTimeMilliseconds(),
            AddedWithinDays = f.AddedWithinDays,
            Sort = (int)f.Sort,
            Descending = f.Descending ? true : null,
            Where = f.Where is { } w ? ToNode(w) : null,
        };
        return JsonSerializer.Serialize(document, Options);
    }

    /// <exception cref="FormatException">The stored filter is malformed or from a newer version.</exception>
    public static ItemQuery Deserialize(string json)
    {
        Document? d;
        try
        {
            d = JsonSerializer.Deserialize<Document>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new FormatException("The smart collection filter is malformed.", ex);
        }

        if (d is null || d.Version is < 1 or > CurrentVersion)
        {
            throw new FormatException("The smart collection filter has an unsupported version.");
        }

        if (d.Version == 1 && d.Where is not null)
        {
            throw new FormatException("A version 1 filter cannot contain compound conditions.");
        }

        ItemQuery query;
        try
        {
            query = new ItemQuery
            {
                Text = d.Text,
                Storage = d.Storage is { } s ? (StoragePresence)s : StoragePresence.None,
                FavoritesOnly = d.FavoritesOnly == true,
                CollectionId = d.CollectionId,
                IncludeSubcollections = d.IncludeSubcollections == true,
                TagId = d.TagId,
                SourceId = d.SourceId,
                Kind = d.Kind is { } k ? (FileKind)k : null,
                MinSizeBytes = d.MinSizeBytes,
                MaxSizeBytes = d.MaxSizeBytes,
                AddedFromUtc = d.AddedFromUtc is { } from ? DateTimeOffset.FromUnixTimeMilliseconds(from) : null,
                AddedBeforeUtc = d.AddedBeforeUtc is { } before ? DateTimeOffset.FromUnixTimeMilliseconds(before) : null,
                AddedWithinDays = d.AddedWithinDays,
                Sort = (ItemSortField)d.Sort,
                Descending = d.Descending == true,
                Where = d.Where is { } node ? FromNode(node, 1) : null,
            };
            ItemQuerySql.Validate(query);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException("The smart collection filter is invalid: " + ex.Message, ex);
        }

        return query;
    }

    private static Node ToNode(SearchExpression e) => e.Kind switch
    {
        SearchExpressionKind.All => new Node { All = e.Children.Select(c => (Node?)ToNode(c)).ToList() },
        SearchExpressionKind.Any => new Node { Any = e.Children.Select(c => (Node?)ToNode(c)).ToList() },
        SearchExpressionKind.Not => new Node { Not = ToNode(e.Children[0]) },
        _ => new Node
        {
            Term = new TermNode
            {
                Field = (int)e.Term!.Field,
                Cmp = (int)e.Term.Comparison,
                Text = e.Term.Text,
                Num = e.Term.Number,
                Id = e.Term.Id,
                Sub = e.Term.IncludeDescendants ? true : null,
            },
        },
    };

    private static SearchExpression FromNode(Node node, int depth)
    {
        if (depth > SearchExpression.MaxDepth)
        {
            throw new ArgumentException("The stored conditions are nested too deeply.");
        }

        var kinds = (node.All is null ? 0 : 1) + (node.Any is null ? 0 : 1) + (node.Not is null ? 0 : 1) + (node.Term is null ? 0 : 1);
        if (kinds != 1)
        {
            throw new ArgumentException("A stored condition must be exactly one of all, any, not or term.");
        }

        if (node.All is { } all)
        {
            return SearchExpression.All(all.Select(n => FromNode(n ?? throw new ArgumentException("Empty condition."), depth + 1)));
        }

        if (node.Any is { } any)
        {
            return SearchExpression.Any(any.Select(n => FromNode(n ?? throw new ArgumentException("Empty condition."), depth + 1)));
        }

        if (node.Not is { } not)
        {
            return SearchExpression.Not(FromNode(not, depth + 1));
        }

        var t = node.Term!;
        return SearchExpression.Of(new SearchTerm((SearchField)t.Field, (SearchComparison)t.Cmp)
        {
            Text = t.Text,
            Number = t.Num,
            Id = t.Id,
            IncludeDescendants = t.Sub == true,
        });
    }

    private sealed class Document
    {
        public int Version { get; set; }

        public string? Text { get; set; }

        public int? Storage { get; set; }

        public bool? FavoritesOnly { get; set; }

        public Guid? CollectionId { get; set; }

        public bool? IncludeSubcollections { get; set; }

        public Guid? TagId { get; set; }

        public Guid? SourceId { get; set; }

        public int? Kind { get; set; }

        public long? MinSizeBytes { get; set; }

        public long? MaxSizeBytes { get; set; }

        public long? AddedFromUtc { get; set; }

        public long? AddedBeforeUtc { get; set; }

        public int? AddedWithinDays { get; set; }

        public int Sort { get; set; }

        public bool? Descending { get; set; }

        public Node? Where { get; set; }
    }

    private sealed class Node
    {
        public List<Node?>? All { get; set; }

        public List<Node?>? Any { get; set; }

        public Node? Not { get; set; }

        public TermNode? Term { get; set; }
    }

    private sealed class TermNode
    {
        public int Field { get; set; }

        public int Cmp { get; set; }

        public string? Text { get; set; }

        public long? Num { get; set; }

        public Guid? Id { get; set; }

        public bool? Sub { get; set; }
    }
}
