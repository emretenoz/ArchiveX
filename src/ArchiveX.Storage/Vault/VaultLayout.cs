using System.Globalization;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Library;

namespace ArchiveX.Storage.Vault;

/// <summary>
/// Folder layout of the managed vault:
/// <c>blobs/ab/cd/&lt;sha256&gt;</c> immutable content, <c>staging/</c> imports in progress,
/// <c>quarantine/</c> blobs that failed verification (kept, never deleted automatically).
/// Staging and blobs share one volume so finalizing is an atomic rename.
/// </summary>
public sealed class VaultLayout
{
    public const string StagingExtension = ".partial";

    public VaultLayout(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        Staging = Path.Combine(Root, "staging");
        Blobs = Path.Combine(Root, "blobs");
        Quarantine = Path.Combine(Root, "quarantine");
    }

    public string Root { get; }

    public string Staging { get; }

    public string Blobs { get; }

    public string Quarantine { get; }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Staging);
        Directory.CreateDirectory(Blobs);
    }

    public string NewStagingPath() => Path.Combine(Staging, Guid.NewGuid().ToString("N") + StagingExtension);

    public string BlobPath(ContentHash hash) => Path.Combine(Root, ManagedBlob.RelativePathFor(hash).Replace('/', Path.DirectorySeparatorChar));

    public string QuarantinePathFor(ContentHash hash, DateTimeOffset now)
    {
        var name = $"{hash.Value}-{now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}";
        var path = Path.Combine(Quarantine, name);
        for (var i = 1; File.Exists(path); i++)
        {
            path = Path.Combine(Quarantine, $"{name}-{i}");
        }

        return path;
    }

    /// <summary>True only for staging files created by ArchiveX: the only files the importer may delete.</summary>
    public bool IsStagingFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return false;
        }

        var full = Path.GetFullPath(path);
        return string.Equals(PathKey.From(Path.GetDirectoryName(full)!), PathKey.From(Staging), StringComparison.Ordinal)
            && full.EndsWith(StagingExtension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="path"/> is inside the vault.</summary>
    public bool Contains(string path)
    {
        var root = PathKey.From(Root);
        var key = PathKey.From(path);
        return key == root || key.StartsWith(root.EndsWith('\\') ? root : root + "\\", StringComparison.Ordinal);
    }
}
