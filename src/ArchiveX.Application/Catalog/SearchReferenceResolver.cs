using ArchiveX.Application.Organization;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;

namespace ArchiveX.Application.Catalog;

/// <summary>Why a tag, collection or folder named in a search could not be used.</summary>
public enum ReferenceProblem
{
    NotFound = 0,
    Ambiguous = 1,
}

public sealed record UnresolvedReference(SearchField Field, string Name, ReferenceProblem Problem);

/// <summary>An expression whose references are resolved to ids, or the names that could not be resolved.</summary>
public sealed record SearchResolution(SearchExpression? Expression, IReadOnlyList<UnresolvedReference> Problems)
{
    public bool Success => Problems.Count == 0;
}

/// <summary>
/// Turns the names in a parsed search (<c>tag:Vergi</c>, <c>collection:"Tatil 2025"</c>, <c>folder:Fotoğraflar</c>) into the
/// ids the catalog evaluates. Names compare case-insensitively with Turkish dotted/dotless I folded (as search does); a
/// folder matches its display name or its full path. Saved searches store the ids, so renaming a tag later keeps them working.
/// </summary>
public static class SearchReferenceResolver
{
    public static async Task<SearchResolution> ResolveAsync(
        SearchExpression? expression,
        ITagService tags,
        ICollectionService collections,
        ISourceService sources,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(collections);
        ArgumentNullException.ThrowIfNull(sources);
        if (expression is null)
        {
            return new SearchResolution(null, []);
        }

        var pending = expression.Terms().Where(t => t.IsReference && t.Id is null).ToList();
        if (pending.Count == 0)
        {
            return new SearchResolution(expression, []);
        }

        var tagList = pending.Any(t => t.Field == SearchField.Tag) ? await tags.ListAsync(cancellationToken).ConfigureAwait(false) : [];
        var collectionList = pending.Any(t => t.Field == SearchField.Collection) ? await collections.ListAllAsync(cancellationToken).ConfigureAwait(false) : [];
        var sourceList = pending.Any(t => t.Field == SearchField.Source) ? await sources.ListSourcesAsync(cancellationToken).ConfigureAwait(false) : [];

        var problems = new List<UnresolvedReference>();
        var resolved = expression.Rewrite(term =>
        {
            if (!term.IsReference || term.Id is not null)
            {
                return null;
            }

            var name = term.Text ?? string.Empty;
            var matches = term.Field switch
            {
                SearchField.Tag => tagList.Where(t => Same(t.Name, name)).Select(t => (t.Id, t.Name)).ToList(),
                SearchField.Collection => collectionList.Where(c => Same(c.Name, name)).Select(c => (c.Id, c.Name)).ToList(),
                _ => sourceList.Where(s => Same(s.DisplayName, name) || SamePath(s.RootPath, name)).Select(s => (s.Id, s.DisplayName)).ToList(),
            };
            if (matches.Count != 1)
            {
                problems.Add(new UnresolvedReference(term.Field, name, matches.Count == 0 ? ReferenceProblem.NotFound : ReferenceProblem.Ambiguous));
                return null;
            }

            return SearchExpression.Of(term with { Id = matches[0].Id, Text = matches[0].Item2 });
        });

        return problems.Count > 0 ? new SearchResolution(null, problems) : new SearchResolution(resolved, []);
    }

    internal static bool Same(string a, string b) =>
        string.Equals(SearchText.Normalize(a.Trim()).ToUpperInvariant(), SearchText.Normalize(b.Trim()).ToUpperInvariant(), StringComparison.Ordinal);

    private static bool SamePath(string root, string text)
    {
        try
        {
            return Path.IsPathFullyQualified(text) && string.Equals(PathKey.From(root), PathKey.From(text), StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
