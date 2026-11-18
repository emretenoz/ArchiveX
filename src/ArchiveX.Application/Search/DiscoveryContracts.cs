using ArchiveX.Domain.Library;

namespace ArchiveX.Application.Search;

/// <summary>Why an item is listed as similar (Phase 12, ADR-089). Values are stable (localized by the UI).</summary>
public enum SimilarityKind
{
    /// <summary>Same SHA-256 content hash: the bytes are identical (exact, verified by hash).</summary>
    IdenticalContent = 0,

    /// <summary>The names are alike (approximate; never proof that the contents are the same).</summary>
    SimilarName = 1,

    /// <summary>Same file type, a size within 5 % and added within 7 days (approximate).</summary>
    SimilarProperties = 2,

    /// <summary>Another file in the same referenced folder (related, not similar).</summary>
    SameFolder = 3,

    /// <summary>Phase 13: the pictures look alike by their perceptual fingerprints (approximate; never proof of identical content).</summary>
    VisuallySimilar = 4,

    /// <summary>Phase 13: taken by the same camera seconds apart (related, not necessarily alike).</summary>
    SameBurst = 5,
}

/// <param name="Score">0–1; 1 for identical content. Approximate kinds only: how alike the names or properties are.</param>
public sealed record SimilarItem(LibraryItem Item, SimilarityKind Kind, double Score)
{
    public bool IsExact => Kind == SimilarityKind.IdenticalContent;
}

/// <summary>
/// Deterministic, bounded similar-file discovery: no file is opened (content identity comes from hashes already recorded by
/// imports and duplicate analysis), every query is limited and cancellable, and each item appears once, under its strongest
/// reason. Media similarity (perceptual hashes) is Phase 13.
/// </summary>
public interface ISimilarItemsService
{
    public const int MaxPerKind = 20;

    Task<IReadOnlyList<SimilarItem>> FindAsync(Guid itemId, CancellationToken cancellationToken = default);
}

/// <summary>Where a search text matched an item.</summary>
[Flags]
public enum MatchFields
{
    None = 0,
    Name = 1,
    Extension = 2,
    Path = 4,
    Description = 8,
    Tags = 16,
    Collections = 32,
    Content = 64,
}

/// <summary>
/// Why one result matched. <see cref="Snippet"/> is a short excerpt of the item's own extracted text with the matched words
/// between <see cref="MatchExplanation.HighlightStart"/> and <see cref="MatchExplanation.HighlightEnd"/> (private-use
/// characters that extracted text never contains); null when the text did not match the content.
/// </summary>
public sealed record MatchExplanation(Guid ItemId, MatchFields Fields, string? Snippet)
{
    public const char HighlightStart = (char)0xE000;
    public const char HighlightEnd = (char)0xE001;
}

/// <summary>Search result explanations ("matched in name / tag / content") for the rows on screen.</summary>
public interface IMatchExplainer
{
    /// <summary>At most this many items per call (one page of results on screen).</summary>
    public const int MaxItems = 200;

    Task<IReadOnlyDictionary<Guid, MatchExplanation>> ExplainAsync(string text, IReadOnlyCollection<Guid> itemIds, CancellationToken cancellationToken = default);
}
