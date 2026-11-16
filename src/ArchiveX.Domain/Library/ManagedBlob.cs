using ArchiveX.Domain.Integrity;

namespace ArchiveX.Domain.Library;

/// <summary>
/// Immutable bytes in the managed store, addressed by SHA-256. Several logical items may share one
/// blob; a blob may only be removed when nothing references it.
/// </summary>
public sealed record ManagedBlob
{
    public required ContentHash Hash { get; init; }

    public required long SizeBytes { get; init; }

    /// <summary>Path relative to the managed storage root, e.g. <c>blobs/ab/cd/abcd…</c>.</summary>
    public required string RelativePath { get; init; }

    public required DateTimeOffset StoredUtc { get; init; }

    public DateTimeOffset? LastVerifiedUtc { get; init; }

    /// <summary>Canonical relative path for a hash: two-level fan-out keeps directories small.</summary>
    public static string RelativePathFor(ContentHash hash)
    {
        if (hash.IsEmpty)
        {
            throw new ArgumentException("Hash is empty.", nameof(hash));
        }

        var v = hash.Value;
        return $"blobs/{v[..2]}/{v[2..4]}/{v}";
    }
}
