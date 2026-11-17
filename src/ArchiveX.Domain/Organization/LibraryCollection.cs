namespace ArchiveX.Domain.Organization;

/// <summary>
/// A virtual group of items. Membership never copies or moves files, and deleting a collection
/// never deletes items.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "'Collection' is the product's domain term for a virtual group of items, not a .NET collection type.")]
public sealed record LibraryCollection
{
    public const int MaxNameLength = 200;

    public required Guid Id { get; init; }

    public Guid? ParentId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>Smart collections have no manual members; their contents come from a stored filter.</summary>
    public bool IsSmart { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public required DateTimeOffset ModifiedUtc { get; init; }

    public static string NormalizeName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxNameLength)
        {
            throw new ArgumentException($"Collection name must be 1-{MaxNameLength} characters.", nameof(name));
        }

        return Search.UntrustedText.RequireSafeName(trimmed, "collection name", nameof(name));
    }
}
