using System.Globalization;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Media;

namespace ArchiveX.Domain.Search;

/// <summary>
/// What a search term looks at. Values are persisted in saved searches (smart collections) and must never change.
/// </summary>
public enum SearchField
{
    /// <summary>Everything the plain search box searches: the full-text index (every column, prefix match) or a name containing the text.</summary>
    Text = 0,

    /// <summary>The display name contains the text (case-insensitive, substring).</summary>
    Name = 1,

    /// <summary>The extension equals the value (lowercase, without dot).</summary>
    Extension = 2,

    /// <summary>The coarse file type (<see cref="FileKind"/>) derived from the extension.</summary>
    Kind = 3,

    /// <summary>A referenced copy's path contains the text (case-insensitive, substring).</summary>
    Path = 4,

    /// <summary>Size in bytes compared with the value.</summary>
    Size = 5,

    /// <summary>The time the item was added to the catalog (Unix milliseconds, or "within N days").</summary>
    Added = 6,

    /// <summary>The item has this tag.</summary>
    Tag = 7,

    /// <summary>The item belongs to this collection (manual members, or the contents of a smart collection).</summary>
    Collection = 8,

    /// <summary>The item has a referenced copy inside this registered folder.</summary>
    Source = 9,

    /// <summary>The item has at least this kind of copy (<see cref="StoragePresence"/>).</summary>
    Storage = 10,

    /// <summary>Favorite (1) or not (0).</summary>
    Favorite = 11,

    /// <summary>The item's combined availability (<see cref="AvailabilityStatus"/>).</summary>
    Availability = 12,

    /// <summary>Extracted document text (full-text index, content column only).</summary>
    Content = 13,

    /// <summary>The item's description (full-text index, description column only).</summary>
    Description = 14,

    // Phase 13: facts recorded by media analysis (MediaInfo table). An item without an analysis record never matches these,
    // except MediaState = NotAnalyzed. Nothing here is derived from the file name.

    /// <summary>Displayed width in pixels (rotation applied).</summary>
    Width = 15,

    /// <summary>Displayed height in pixels (rotation applied).</summary>
    Height = 16,

    /// <summary>Playing time in milliseconds (audio and video).</summary>
    Duration = 17,

    /// <summary>Landscape, portrait or square (<see cref="MediaOrientation"/>), from the displayed width and height.</summary>
    Orientation = 18,

    /// <summary>
    /// When the picture or video was taken, as the camera's own clock recorded it (milliseconds of that wall-clock time
    /// counted as if it were UTC; no time-zone conversion), or "within N days".
    /// </summary>
    Taken = 19,

    /// <summary>Camera make or model contains the text.</summary>
    Camera = 20,

    /// <summary>The embedded artist tag contains the text.</summary>
    Artist = 21,

    /// <summary>The embedded album tag contains the text.</summary>
    Album = 22,

    /// <summary>The embedded genre tag contains the text.</summary>
    Genre = 23,

    /// <summary>The video or audio codec name contains the text.</summary>
    Codec = 24,

    /// <summary>Video frames per second (rounded to a whole number for "equals").</summary>
    FrameRate = 25,

    /// <summary>The file declares a location (1) or not (0). Only the presence is searchable, never coordinates.</summary>
    Location = 26,

    /// <summary>The state of the item's media analysis (<see cref="MediaAnalysisState"/>).</summary>
    MediaState = 27,

    /// <summary>The picture is in a group of visually similar pictures (1) or not (0) — an estimate, never proof.</summary>
    VisuallySimilar = 28,

    /// <summary>The picture belongs to a burst (same camera, taken seconds apart) (1) or not (0).</summary>
    Burst = 29,
}

/// <summary>How a term compares its field with its value. Values are persisted and must never change.</summary>
public enum SearchComparison
{
    Contains = 0,
    Equals = 1,
    Less = 2,
    LessOrEqual = 3,
    Greater = 4,
    GreaterOrEqual = 5,

    /// <summary><see cref="SearchField.Added"/> within the last <see cref="SearchTerm.Number"/> days, evaluated when the search runs.</summary>
    WithinDays = 6,
}

/// <summary>Node kinds of a <see cref="SearchExpression"/>. Values are persisted.</summary>
public enum SearchExpressionKind
{
    /// <summary>Every child matches (AND).</summary>
    All = 0,

    /// <summary>At least one child matches (OR).</summary>
    Any = 1,

    /// <summary>The single child does not match.</summary>
    Not = 2,

    /// <summary>A leaf condition.</summary>
    Term = 3,
}

/// <summary>
/// One condition of a compound search. Which value is used depends on <see cref="Field"/>:
/// text fields use <see cref="Text"/>; Size, Added, Kind, Storage, Favorite and Availability use <see cref="Number"/>;
/// Tag, Collection and Source use <see cref="Id"/> (and keep the name in <see cref="Text"/> for display only).
/// </summary>
public sealed record SearchTerm(SearchField Field, SearchComparison Comparison)
{
    public string? Text { get; init; }

    public long? Number { get; init; }

    public Guid? Id { get; init; }

    /// <summary>Collection terms: also members of the collection's descendants.</summary>
    public bool IncludeDescendants { get; init; }

    /// <summary>True for Tag, Collection and Source terms (they refer to catalog rows by id).</summary>
    public bool IsReference => Field is SearchField.Tag or SearchField.Collection or SearchField.Source;
}

/// <summary>
/// Immutable tree of search conditions combined with AND (<see cref="SearchExpressionKind.All"/>), OR
/// (<see cref="SearchExpressionKind.Any"/>) and NOT. Built by <see cref="SearchSyntax"/> or in code, validated by
/// <see cref="Validate"/>, compiled to parameterized SQL by the catalog. Never contains SQL or FTS syntax.
/// </summary>
public sealed class SearchExpression : IEquatable<SearchExpression>
{
    public const int MaxDepth = 8;
    public const int MaxTerms = 32;
    public const int MaxTextLength = 256;

    /// <summary>Largest number a media condition accepts (pixels, milliseconds, frames per second): about 31 years of playing time.</summary>
    public const long MaxMediaNumber = 1_000_000_000_000;

    private SearchExpression(SearchExpressionKind kind, IReadOnlyList<SearchExpression> children, SearchTerm? term)
    {
        Kind = kind;
        Children = children;
        Term = term;
    }

    public SearchExpressionKind Kind { get; }

    public IReadOnlyList<SearchExpression> Children { get; }

    public SearchTerm? Term { get; }

    public static SearchExpression Of(SearchTerm term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return new SearchExpression(SearchExpressionKind.Term, [], term);
    }

    public static SearchExpression All(params SearchExpression[] children) => Group(SearchExpressionKind.All, children);

    public static SearchExpression All(IEnumerable<SearchExpression> children) => Group(SearchExpressionKind.All, children.ToArray());

    public static SearchExpression Any(params SearchExpression[] children) => Group(SearchExpressionKind.Any, children);

    public static SearchExpression Any(IEnumerable<SearchExpression> children) => Group(SearchExpressionKind.Any, children.ToArray());

    public static SearchExpression Not(SearchExpression child)
    {
        ArgumentNullException.ThrowIfNull(child);
        return new SearchExpression(SearchExpressionKind.Not, [child], null);
    }

    private static SearchExpression Group(SearchExpressionKind kind, SearchExpression[] children)
    {
        ArgumentNullException.ThrowIfNull(children);
        if (children.Any(c => c is null))
        {
            throw new ArgumentException("A group cannot contain null.", nameof(children));
        }

        return new SearchExpression(kind, children, null);
    }

    /// <summary>Number of leaf terms.</summary>
    public int TermCount => Kind == SearchExpressionKind.Term ? 1 : Children.Sum(c => c.TermCount);

    /// <summary>Nesting depth (a single term is 1).</summary>
    public int Depth => Kind == SearchExpressionKind.Term ? 1 : 1 + (Children.Count == 0 ? 0 : Children.Max(c => c.Depth));

    /// <summary>Every leaf term, depth first.</summary>
    public IEnumerable<SearchTerm> Terms()
    {
        if (Term is { } t)
        {
            yield return t;
        }

        foreach (var child in Children)
        {
            foreach (var term in child.Terms())
            {
                yield return term;
            }
        }
    }

    /// <summary>A copy with every term replaced by <paramref name="map"/> (null keeps the term).</summary>
    public SearchExpression Rewrite(Func<SearchTerm, SearchExpression?> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return Kind switch
        {
            SearchExpressionKind.Term => map(Term!) ?? this,
            SearchExpressionKind.Not => Not(Children[0].Rewrite(map)),
            _ => new SearchExpression(Kind, Children.Select(c => c.Rewrite(map)).ToArray(), null),
        };
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> when the expression is too large, a group is empty, a NOT does not have exactly
    /// one child, or a term's field, comparison and value do not fit together.
    /// </summary>
    public void Validate()
    {
        if (Depth > MaxDepth)
        {
            throw new ArgumentException($"The search is nested too deeply (at most {MaxDepth} levels).");
        }

        if (TermCount > MaxTerms)
        {
            throw new ArgumentException($"The search has too many conditions (at most {MaxTerms}).");
        }

        ValidateNode(this);
    }

    private static void ValidateNode(SearchExpression node)
    {
        switch (node.Kind)
        {
            case SearchExpressionKind.Term:
                ValidateTerm(node.Term!);
                return;
            case SearchExpressionKind.Not when node.Children.Count != 1:
                throw new ArgumentException("NOT needs exactly one condition.");
            case SearchExpressionKind.All or SearchExpressionKind.Any when node.Children.Count == 0:
                throw new ArgumentException("A group needs at least one condition.");
            case SearchExpressionKind.All or SearchExpressionKind.Any or SearchExpressionKind.Not:
                break;
            default:
                throw new ArgumentException("Unknown expression kind.");
        }

        foreach (var child in node.Children)
        {
            ValidateNode(child);
        }
    }

    public static void ValidateTerm(SearchTerm term)
    {
        ArgumentNullException.ThrowIfNull(term);
        if (!Enum.IsDefined(term.Field) || !Enum.IsDefined(term.Comparison))
        {
            throw new ArgumentException("Unknown search field or comparison.");
        }

        switch (term.Field)
        {
            case SearchField.Text or SearchField.Name or SearchField.Path or SearchField.Content or SearchField.Description
                or SearchField.Camera or SearchField.Artist or SearchField.Album or SearchField.Genre or SearchField.Codec:
                Require(term.Comparison == SearchComparison.Contains, term);
                RequireText(term);
                break;
            case SearchField.Width or SearchField.Height or SearchField.Duration or SearchField.FrameRate:
                Require(term.Comparison is not (SearchComparison.Contains or SearchComparison.WithinDays), term);
                Require(term.Number is >= 0 and <= MaxMediaNumber, term);
                break;
            case SearchField.Taken:
                Require(term.Comparison != SearchComparison.Contains, term);
                Require(term.Comparison == SearchComparison.WithinDays
                    ? term.Number is >= 1 and <= 36_500
                    : term.Number is { } taken && taken >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && taken <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), term);
                break;
            case SearchField.Orientation:
                Require(term.Comparison == SearchComparison.Equals && term.Number is { } o && Enum.IsDefined((MediaOrientation)o), term);
                break;
            case SearchField.Location or SearchField.VisuallySimilar or SearchField.Burst:
                Require(term.Comparison == SearchComparison.Equals && term.Number is 0 or 1, term);
                break;
            case SearchField.MediaState:
                Require(term.Comparison == SearchComparison.Equals && term.Number is { } st && Enum.IsDefined((MediaAnalysisState)st), term);
                break;
            case SearchField.Extension:
                Require(term.Comparison == SearchComparison.Equals, term);
                RequireText(term);
                if (term.Text!.Length > 32 || !term.Text.All(c => char.IsAsciiLetterOrDigit(c) && !char.IsAsciiLetterUpper(c)))
                {
                    throw new ArgumentException("An extension is lowercase letters and digits without a dot.");
                }

                break;
            case SearchField.Size:
                Require(term.Comparison is not (SearchComparison.Contains or SearchComparison.WithinDays), term);
                Require(term.Number is >= 0, term);
                break;
            case SearchField.Added:
                Require(term.Comparison != SearchComparison.Contains, term);
                Require(term.Comparison == SearchComparison.WithinDays
                    ? term.Number is >= 1 and <= 36_500
                    : term.Number is { } ms && ms >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(), term);
                break;
            case SearchField.Kind:
                Require(term.Comparison == SearchComparison.Equals && term.Number is { } k && Enum.IsDefined((FileKind)k), term);
                break;
            case SearchField.Storage:
                Require(term.Comparison == SearchComparison.Equals && term.Number is 1 or 2 or 3, term);
                break;
            case SearchField.Favorite:
                Require(term.Comparison == SearchComparison.Equals && term.Number is 0 or 1, term);
                break;
            case SearchField.Availability:
                Require(term.Comparison == SearchComparison.Equals && term.Number is { } a && Enum.IsDefined((AvailabilityStatus)a), term);
                break;
            case SearchField.Tag or SearchField.Collection or SearchField.Source:
                Require(term.Comparison == SearchComparison.Equals && term.Id is { } id && id != Guid.Empty, term);
                if (term.Text is { Length: > MaxTextLength })
                {
                    throw new ArgumentException("The stored name is too long.");
                }

                break;
        }

        if (term.IncludeDescendants && term.Field != SearchField.Collection)
        {
            throw new ArgumentException("Only a collection condition can include subcollections.");
        }
    }

    private static void Require(bool condition, SearchTerm term)
    {
        if (!condition)
        {
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                $"The condition on {term.Field} has an invalid comparison or value."));
        }
    }

    private static void RequireText(SearchTerm term)
    {
        if (string.IsNullOrWhiteSpace(term.Text))
        {
            throw new ArgumentException("A text condition needs a value.");
        }

        if (term.Text.Length > MaxTextLength)
        {
            throw new ArgumentException($"A text condition is at most {MaxTextLength} characters.");
        }
    }

    public bool Equals(SearchExpression? other) =>
        other is not null && Kind == other.Kind && Equals(Term, other.Term) && Children.SequenceEqual(other.Children);

    public override bool Equals(object? obj) => obj is SearchExpression e && Equals(e);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Term);
        foreach (var child in Children)
        {
            hash.Add(child);
        }

        return hash.ToHashCode();
    }

    /// <summary>Canonical text (English field names) — the same as <see cref="SearchSyntax.Format(SearchExpression)"/>.</summary>
    public override string ToString() => SearchSyntax.Format(this);
}
