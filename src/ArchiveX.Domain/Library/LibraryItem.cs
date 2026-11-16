using ArchiveX.Domain.Integrity;

namespace ArchiveX.Domain.Library;

/// <summary>
/// A logical library entry with a stable identity. Physical bytes are described by
/// <see cref="FileLocation"/> rows; <see cref="Storage"/> and <see cref="Availability"/>
/// summarize them.
/// </summary>
public sealed record LibraryItem
{
    public required Guid Id { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Lowercase extension without the dot; empty when the name has none.</summary>
    public required string Extension { get; init; }

    public string? Description { get; init; }

    public bool IsFavorite { get; init; }

    public long SizeBytes { get; init; }

    public ContentHash ContentHash { get; init; }

    public required StoragePresence Storage { get; init; }

    public required AvailabilityStatus Availability { get; init; }

    public required DateTimeOffset AddedUtc { get; init; }

    public required DateTimeOffset ModifiedUtc { get; init; }

    /// <summary>Set when the item is in the ArchiveX trash. Trashing never touches files.</summary>
    public DateTimeOffset? TrashedUtc { get; init; }

    public bool IsTrashed => TrashedUtc is not null;

    /// <summary>Lowercase extension without the leading dot, derived from a file name.</summary>
    public static string ExtensionOf(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var ext = Path.GetExtension(fileName);
        return ext.Length > 1 ? ext[1..].ToLowerInvariant() : string.Empty;
    }
}
