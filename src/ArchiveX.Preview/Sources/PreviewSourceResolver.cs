using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Library;

namespace ArchiveX.Preview.Sources;

/// <summary>
/// Chooses the copy of an item that previews read. Order: managed copies (verified, immutable), then referenced
/// copies the catalog believes available, then the rest. Each candidate is checked on disk now (metadata only —
/// file contents are not opened here). Cloud placeholders are reported as <see cref="SourceStatus.OnlineOnly"/>
/// and symbolic links as <see cref="SourceStatus.Link"/>; neither is read.
/// </summary>
public sealed class PreviewSourceResolver : IPreviewSourceResolver
{
    // Attributes Windows sets on cloud files whose bytes are not stored locally (reading them downloads them).
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    private readonly ILibraryCatalog _catalog;
    private readonly IManagedStorageLocation _vault;
    private readonly IClock _clock;

    public PreviewSourceResolver(ILibraryCatalog catalog, IManagedStorageLocation vault, IClock clock)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<SourceResolution> ResolveAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        var item = await _catalog.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return new SourceResolution(SourceStatus.ItemNotFound, null);
        }

        var locations = await _catalog.GetLocationsAsync(itemId, cancellationToken).ConfigureAwait(false);
        var snapshot = new LibraryItemSnapshot(item, locations);
        var candidates = locations
            .Where(l => l.Availability != AvailabilityStatus.Deleted)
            .OrderBy(l => l.Kind == StorageKind.Managed ? 0 : l.Availability == AvailabilityStatus.Available ? 1 : 2)
            .ToList();
        if (candidates.Count == 0)
        {
            return new SourceResolution(SourceStatus.NoLocation, null) { Item = snapshot };
        }

        var lastKnown = candidates.Select(LastKnownIdentity).FirstOrDefault(i => i is not null);
        string? vaultRoot = null;
        var best = SourceStatus.Missing;
        PreviewSource? onlineOnly = null;

        foreach (var location in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path;
            if (location.Kind == StorageKind.Managed)
            {
                vaultRoot ??= await _vault.GetRootAsync(cancellationToken).ConfigureAwait(false);
                path = Path.Combine(vaultRoot, ManagedBlob.RelativePathFor(location.BlobHash).Replace('/', Path.DirectorySeparatorChar));
            }
            else if (!string.IsNullOrWhiteSpace(location.Path))
            {
                path = location.Path;
            }
            else
            {
                continue;
            }

            var (status, info) = Probe(path);
            if (status == SourceStatus.Available || status == SourceStatus.OnlineOnly)
            {
                var source = Build(item, location, path, info!);
                if (status == SourceStatus.Available)
                {
                    return new SourceResolution(SourceStatus.Available, source) { Item = snapshot, LastKnownIdentity = lastKnown };
                }

                onlineOnly ??= source;
            }

            if (Rank(status) > Rank(best))
            {
                best = status;
            }
        }

        if (onlineOnly is not null)
        {
            return new SourceResolution(SourceStatus.OnlineOnly, onlineOnly) { Item = snapshot, LastKnownIdentity = lastKnown };
        }

        return new SourceResolution(best, null) { Item = snapshot, LastKnownIdentity = lastKnown };
    }

    /// <summary>Identity of the bytes a location described when the catalog last saw them.</summary>
    internal static string? LastKnownIdentity(FileLocation location) => location.Kind switch
    {
        StorageKind.Managed when !location.BlobHash.IsEmpty => ManagedIdentity(location.BlobHash.Value),
        StorageKind.Referenced when location.Path is not null && location.LastWriteUtc is { } written =>
            ReferencedIdentity(location.Path, location.SizeBytes, written),
        _ => null,
    };

    internal static string ManagedIdentity(string hash) => "blob:" + hash;

    internal static string ReferencedIdentity(string path, long length, DateTimeOffset lastWriteUtc) =>
        string.Create(CultureInfo.InvariantCulture, $"ref:{PathKey.From(path)}|{length}|{lastWriteUtc.ToUnixTimeMilliseconds()}");

    private PreviewSource Build(LibraryItem item, FileLocation location, string path, FileInfo info)
    {
        var lastWrite = SafeFile.Truncate(info.LastWriteTimeUtc);
        DateTimeOffset? created = null;
        try
        {
            created = SafeFile.Truncate(info.CreationTimeUtc);
        }
        catch (Exception ex) when (SafeFile.IsIo(ex))
        {
            // creation time is informative only
        }

        var managed = location.Kind == StorageKind.Managed;
        return new PreviewSource
        {
            ItemId = item.Id,
            DisplayName = item.DisplayName,
            Extension = item.Extension,
            Path = path,
            LocationId = location.Id,
            Kind = location.Kind,
            Length = info.Length,
            LastWriteUtc = lastWrite,
            CreationUtc = managed ? null : created, // a blob's creation time is the import time, not the original's
            CheckedUtc = _clock.UtcNow,
            ContentHash = managed ? location.BlobHash : item.ContentHash,
            ChangedSinceScan = !managed && (info.Length != location.SizeBytes || location.LastWriteUtc != lastWrite),
            ContentIdentity = managed ? ManagedIdentity(location.BlobHash.Value) : ReferencedIdentity(path, info.Length, lastWrite),
        };
    }

    /// <summary>Reads only file-system metadata. Never opens the file and never follows links.</summary>
    internal static (SourceStatus Status, FileInfo? Info) Probe(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                return (SourceStatus.Offline, null);
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return (SourceStatus.Missing, null);
            }

            var attributes = info.Attributes;
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                return (SourceStatus.Missing, null);
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is not null)
            {
                return (SourceStatus.Link, null);
            }

            if ((attributes & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0)
            {
                return (SourceStatus.OnlineOnly, info);
            }

            return (SourceStatus.Available, info);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (SourceStatus.Inaccessible, null);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            return (SourceStatus.Inaccessible, null);
        }
    }

    private static int Rank(SourceStatus status) => status switch
    {
        SourceStatus.Inaccessible => 4,
        SourceStatus.Link => 3,
        SourceStatus.Offline => 2,
        SourceStatus.Missing => 1,
        _ => 0,
    };
}
