using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Organization;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Application.FileOperations;

/// <summary>One side of a comparison: what the catalog says about an item, and which of its files was compared.</summary>
public sealed record ComparedItem(
    Guid ItemId,
    string Name,
    string Extension,
    long SizeBytes,
    DateTimeOffset? LastWriteUtc,
    StoragePresence Storage,
    AvailabilityStatus Availability,
    bool IsFavorite,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Collections,
    IReadOnlyList<string> Paths,
    string? ComparedPath);

/// <summary>What the bytes say.</summary>
public enum ContentVerdict
{
    /// <summary>Both files were read now and their SHA-256 values are equal.</summary>
    Identical = 0,

    /// <summary>Both files were read now and their SHA-256 values differ.</summary>
    Different = 1,

    /// <summary>The sizes differ, so the contents differ (nothing had to be read).</summary>
    DifferentSize = 2,

    /// <summary>One of the items has no copy that can be read now (offline, missing, cloud-only, link).</summary>
    Unavailable = 3,
}

public sealed record ComparisonResult(ComparedItem First, ComparedItem Second, ContentVerdict Content, string? FirstHash, string? SecondHash);

/// <summary>
/// Phase 19 file and metadata comparison (read-only, ADR-144). Content is compared by SHA-256 of both files read now — never by name,
/// size or time alone. Files are opened read-only; cloud placeholders and links are not read (no download is started).
/// </summary>
public sealed class FileComparisonService
{
    private readonly ILibraryCatalog _catalog;
    private readonly ITagService _tags;
    private readonly ICollectionService _collections;
    private readonly IFileOperationStore _store;
    private readonly IFileOperationFileSystem _fs;
    private readonly IContentHasher _hasher;

    public FileComparisonService(ILibraryCatalog catalog, ITagService tags, ICollectionService collections, IFileOperationStore store, IFileOperationFileSystem fs, IContentHasher hasher)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _tags = tags ?? throw new ArgumentNullException(nameof(tags));
        _collections = collections ?? throw new ArgumentNullException(nameof(collections));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fs = fs ?? throw new ArgumentNullException(nameof(fs));
        _hasher = hasher ?? throw new ArgumentNullException(nameof(hasher));
    }

    public async Task<ComparisonResult> CompareAsync(Guid first, Guid second, CancellationToken cancellationToken = default)
    {
        var vault = await _store.GetVaultRootAsync(cancellationToken).ConfigureAwait(false);
        var a = await DescribeAsync(first, vault, cancellationToken).ConfigureAwait(false);
        var b = await DescribeAsync(second, vault, cancellationToken).ConfigureAwait(false);
        if (a.ComparedPath is null || b.ComparedPath is null)
        {
            return new ComparisonResult(a, b, ContentVerdict.Unavailable, null, null);
        }

        var sizeA = _fs.Probe(a.ComparedPath).Size;
        var sizeB = _fs.Probe(b.ComparedPath).Size;
        if (sizeA != sizeB)
        {
            return new ComparisonResult(a, b, ContentVerdict.DifferentSize, null, null);
        }

        var hashA = (await _hasher.ComputeFileAsync(a.ComparedPath, null, cancellationToken).ConfigureAwait(false)).Value;
        var hashB = string.Equals(a.ComparedPath, b.ComparedPath, StringComparison.OrdinalIgnoreCase)
            ? hashA
            : (await _hasher.ComputeFileAsync(b.ComparedPath, null, cancellationToken).ConfigureAwait(false)).Value;
        return new ComparisonResult(a, b, string.Equals(hashA, hashB, StringComparison.Ordinal) ? ContentVerdict.Identical : ContentVerdict.Different, hashA, hashB);
    }

    private async Task<ComparedItem> DescribeAsync(Guid itemId, string vault, CancellationToken cancellationToken)
    {
        var item = await _catalog.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false)
            ?? throw new CatalogNotFoundException($"Item {itemId} does not exist.");
        var locations = await _catalog.GetLocationsAsync(itemId, cancellationToken).ConfigureAwait(false);
        var tags = (await _tags.GetTagsForItemAsync(itemId, cancellationToken).ConfigureAwait(false)).Select(t => t.Name).Order(StringComparer.CurrentCulture).ToList();
        var collections = (await _collections.GetCollectionsForItemAsync(itemId, cancellationToken).ConfigureAwait(false)).Select(c => c.Name).Order(StringComparer.CurrentCulture).ToList();
        var paths = new List<string>();
        string? compared = null;
        DateTimeOffset? lastWrite = null;
        foreach (var location in locations.OrderByDescending(l => l.Kind))
        {
            var path = location.Kind == StorageKind.Referenced
                ? location.Path
                : Path.Combine(vault, ManagedBlob.RelativePathFor(location.BlobHash).Replace('/', Path.DirectorySeparatorChar));
            if (path is null)
            {
                continue;
            }

            if (location.Kind == StorageKind.Referenced)
            {
                paths.Add(path);
                lastWrite ??= location.LastWriteUtc;
            }

            if (compared is null && location.Availability is AvailabilityStatus.Available or AvailabilityStatus.Unknown && Readable(path))
            {
                compared = path;
            }
        }

        return new ComparedItem(item.Id, item.DisplayName, item.Extension, item.SizeBytes, lastWrite, item.Storage, item.Availability, item.IsFavorite,
            tags, collections, paths, compared);
    }

    private bool Readable(string path)
    {
        try
        {
            return _fs.Probe(path).IsRegularFile;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
