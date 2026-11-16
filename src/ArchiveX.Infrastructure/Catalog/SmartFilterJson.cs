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
/// </summary>
internal static class SmartFilterJson
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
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
            Version = CurrentVersion,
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

        var query = new ItemQuery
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
        };

        try
        {
            ItemQuerySql.Validate(query);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException("The smart collection filter is invalid: " + ex.Message, ex);
        }

        return query;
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
    }
}
