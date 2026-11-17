using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;

namespace ArchiveX.Application.Catalog;

/// <summary>Conversions between the flat filters of <see cref="ItemQuery"/> and a <see cref="SearchExpression"/>.</summary>
public static class ItemQueryExpression
{
    /// <summary>
    /// The filter part of <paramref name="query"/> (text, storage, favorites, collection, tag, folder, type, size, dates and
    /// <see cref="ItemQuery.Where"/>) as one AND expression with the same meaning; null when the query has no filter (every
    /// item matches). Used to evaluate a smart collection inside another search, and by equivalence tests.
    /// </summary>
    public static SearchExpression? FromFilters(ItemQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parts = new List<SearchExpression>();
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var text = query.Text.Trim();
            parts.Add(Term(new SearchTerm(SearchField.Text, SearchComparison.Contains)
            {
                Text = text.Length > SearchRequest.MaxTextLength ? text[..SearchRequest.MaxTextLength] : text,
            }));
        }

        if (query.Storage != StoragePresence.None)
        {
            parts.Add(Term(new SearchTerm(SearchField.Storage, SearchComparison.Equals) { Number = (long)query.Storage }));
        }

        if (query.FavoritesOnly)
        {
            parts.Add(Term(new SearchTerm(SearchField.Favorite, SearchComparison.Equals) { Number = 1 }));
        }

        if (query.CollectionId is { } collection)
        {
            parts.Add(Term(new SearchTerm(SearchField.Collection, SearchComparison.Equals) { Id = collection, IncludeDescendants = query.IncludeSubcollections }));
        }

        if (query.TagId is { } tag)
        {
            parts.Add(Term(new SearchTerm(SearchField.Tag, SearchComparison.Equals) { Id = tag }));
        }

        if (query.SourceId is { } source)
        {
            parts.Add(Term(new SearchTerm(SearchField.Source, SearchComparison.Equals) { Id = source }));
        }

        if (query.Kind is { } kind)
        {
            parts.Add(Term(new SearchTerm(SearchField.Kind, SearchComparison.Equals) { Number = (long)kind }));
        }

        if (query.MinSizeBytes is { } min)
        {
            parts.Add(Term(new SearchTerm(SearchField.Size, SearchComparison.GreaterOrEqual) { Number = min }));
        }

        if (query.MaxSizeBytes is { } max)
        {
            parts.Add(Term(new SearchTerm(SearchField.Size, SearchComparison.Less) { Number = max }));
        }

        if (query.AddedFromUtc is { } from)
        {
            parts.Add(Term(new SearchTerm(SearchField.Added, SearchComparison.GreaterOrEqual) { Number = from.ToUnixTimeMilliseconds() }));
        }

        if (query.AddedBeforeUtc is { } before)
        {
            parts.Add(Term(new SearchTerm(SearchField.Added, SearchComparison.Less) { Number = before.ToUnixTimeMilliseconds() }));
        }

        if (query.AddedWithinDays is { } days)
        {
            parts.Add(Term(new SearchTerm(SearchField.Added, SearchComparison.WithinDays) { Number = days }));
        }

        if (query.Where is { } where)
        {
            parts.Add(where);
        }

        return parts.Count switch
        {
            0 => null,
            1 => parts[0],
            _ => SearchExpression.All(parts),
        };
    }

    /// <summary>Number of conditions a query applies (flat filters plus expression terms), for the "active filters" badge.</summary>
    public static int CountConditions(ItemQuery query) => FromFilters(query with { Text = null })?.TermCount ?? 0;

    private static SearchExpression Term(SearchTerm term) => SearchExpression.Of(term);
}
