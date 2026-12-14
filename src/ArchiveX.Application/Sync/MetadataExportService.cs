using System.Diagnostics;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Application.Sync;

/// <summary>Progress of an export or import: real counts, no estimated percentages.</summary>
public sealed record SyncProgress(SyncPhase Phase, long Done, long? Total);

public enum SyncPhase
{
    Selecting = 0,
    Writing = 1,
    Verifying = 2,
    Copying = 3,
    Analyzing = 4,
    Applying = 5,
}

/// <summary>
/// Writes portable metadata packages (ADR-120, ADR-122): select → preview → write to a temporary file next to the destination →
/// verify by reading it back completely → rename into place. Two bounded passes over the selection (references, then records), so a
/// catalog of any size is exported with constant memory apart from the definitions (tags, collections, folders). Exporting never
/// copies, opens or reads a file of the library, and never sends anything anywhere.
/// </summary>
public sealed class MetadataExportService
{
    private const int PageSize = 500;

    private readonly ISyncCatalog _catalog;
    private readonly IDeviceIdentityStore _identity;
    private readonly ILibraryDatabase _database;
    private readonly IClock _clock;
    private readonly ILogger<MetadataExportService> _logger;

    private readonly PathProtection _protection;

    public MetadataExportService(ISyncCatalog catalog, IDeviceIdentityStore identity, ILibraryDatabase database, IClock clock, ILogger<MetadataExportService> logger,
        PathProtection protection)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _protection = protection ?? throw new ArgumentNullException(nameof(protection));
    }

    /// <summary>Test seam: runs after the package is written and before it is verified (fault injection).</summary>
    internal Action<string>? AfterWriteHook { get; set; }

    public async Task<ExportPreview> PreviewAsync(ExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var pages = await SelectionPages.CreateAsync(_catalog, request, cancellationToken);
        var selection = await SelectAsync(request, pages, null, cancellationToken);
        var all = await _catalog.CountExportItemsAsync(new ExportRequest(), cancellationToken);
        var (content, gps) = await _catalog.CountSensitiveAsync(request, cancellationToken);
        var notes = new List<string>();
        if (selection.SmartReferences > 0)
        {
            notes.Add("smart-dependencies");
        }

        if (selection.Ancestors > 0)
        {
            notes.Add("ancestor-collections");
        }

        var tombstones = request.Categories.HasFlag(PortableCategories.Tombstones)
            ? (await _catalog.ReadTombstonesAsync(!request.IsPartial, cancellationToken)).Count(t => Included(t, request.Categories))
            : 0;
        return new ExportPreview(selection.Items, selection.Tags.Count, selection.Collections.Count, selection.Sources.Count, tombstones,
            Math.Max(0, all - selection.Items), request.Categories.HasFlag(PortableCategories.ContentText) ? content : 0,
            request.Categories.HasFlag(PortableCategories.MediaLocation) ? gps : 0, request.Categories, request.IsPartial, notes);
    }

    private static bool Included(PortableTombstone t, PortableCategories categories) => t.Kind switch
    {
        TombstoneKind.Tag => categories.HasFlag(PortableCategories.Tags),
        TombstoneKind.Collection => categories.HasFlag(PortableCategories.Collections) || categories.HasFlag(PortableCategories.SmartCollections),
        _ => true,
    };

    private sealed record Selection(long Items, SortedSet<Guid> Tags, List<PortableCollection> Collections, SortedSet<Guid> Sources, int SmartReferences, int Ancestors);

    /// <summary>Pass 1: the selected items and every definition they need (dependency expansion: definitions only, never more items).</summary>
    private async Task<Selection> SelectAsync(ExportRequest request, SelectionPages pages, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var categories = request.Categories;
        var tags = new SortedSet<Guid>();
        var collections = new HashSet<Guid>();
        var sources = new SortedSet<Guid>();
        long items = 0;
        pages.Rewind();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await pages.NextAsync(ct);
            foreach (var item in page)
            {
                items++;
                if (categories.HasFlag(PortableCategories.Tags))
                {
                    tags.UnionWith(item.Tags);
                }

                if (categories.HasFlag(PortableCategories.Collections))
                {
                    collections.UnionWith(item.Collections);
                }

                if (categories.HasFlag(PortableCategories.Locations))
                {
                    sources.UnionWith(item.Sources);
                }
            }

            if (tags.Count > PortableFormat.MaxDefinitions || collections.Count > PortableFormat.MaxDefinitions)
            {
                throw new InvalidOperationException($"The selection uses more than {PortableFormat.MaxDefinitions} tags or collections.");
            }

            progress?.Report(new SyncProgress(SyncPhase.Selecting, items, null));
            if (page.Count < PageSize)
            {
                break;
            }
        }

        // A collection selected explicitly in the filter is exported as a definition even when it is empty.
        if (categories.HasFlag(PortableCategories.Collections) && request.Filter?.CollectionId is { } scoped)
        {
            collections.Add(scoped);
        }

        if (categories.HasFlag(PortableCategories.Tags) && request.Filter?.TagId is { } scopedTag)
        {
            tags.Add(scopedTag);
        }

        var smartReferences = 0;
        if (categories.HasFlag(PortableCategories.SmartCollections))
        {
            foreach (var (id, references) in await _catalog.ReadSmartCollectionRefsAsync(ct))
            {
                collections.Add(id);
                foreach (var reference in references)
                {
                    smartReferences++;
                    collections.Add(reference); // unknown ids are dropped by ReadCollections/ReadTags
                    if (categories.HasFlag(PortableCategories.Tags))
                    {
                        tags.Add(reference);
                    }
                }
            }
        }

        var excluded = new HashSet<Guid>(request.ExcludeCollections);
        var definitions = await _catalog.ReadCollectionsAsync(collections, categories.HasFlag(PortableCategories.SmartCollections), ct);
        var kept = new List<PortableCollection>();
        var keptIds = new HashSet<Guid>();
        var ancestors = 0;
        foreach (var c in definitions)
        {
            if (excluded.Contains(c.Id) || (c.ParentId is { } p && !keptIds.Contains(p)))
            {
                excluded.Add(c.Id); // an excluded collection takes its sub-collections with it
                continue;
            }

            if (c.IsSmart && !categories.HasFlag(PortableCategories.SmartCollections))
            {
                continue;
            }

            if (!c.IsSmart && !categories.HasFlag(PortableCategories.Collections))
            {
                continue;
            }

            if (!collections.Contains(c.Id))
            {
                ancestors++;
            }

            kept.Add(c);
            keptIds.Add(c.Id);
        }

        var tagDefinitions = await _catalog.ReadTagsAsync(tags, ct);
        return new Selection(items, new SortedSet<Guid>(tagDefinitions.Select(t => t.Id)), kept, sources, smartReferences, ancestors);
    }

    /// <summary>
    /// RA-03: a package this device exported was delivered to the paired device <paramref name="peer"/> (sent over the LAN): what the
    /// export recorded becomes an agreement with that device only. A package of another device, or an unreadable one, binds nothing.
    /// Returns the number of items bound.
    /// </summary>
    public async Task<long> RecordDeliveredAsync(string packagePath, Guid peer, CancellationToken cancellationToken = default)
    {
        var path = PathPolicy.Require(packagePath, "package file");
        var identity = _identity.GetIdentity();
        PortableManifest manifest;
        try
        {
            using var reader = PortablePackageReader.Open(path);
            manifest = reader.Manifest;
        }
        catch (Exception ex) when (ex is PortablePackageException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "A sent package could not be read to record its delivery");
            return 0;
        }

        if (!identity.IsUsable || manifest.OriginDeviceId != identity.DeviceId || peer == identity.DeviceId)
        {
            return 0;
        }

        var bound = await _catalog.BindExportToPeerAsync(manifest.PackageId, peer, manifest.Categories, cancellationToken);
        _logger.LogInformation("Package {PackageId} delivered to {Peer}: {Items} exported values bound to that device", manifest.PackageId, peer, bound);
        return bound;
    }

    /// <exception cref="InvalidOperationException">The device identity cannot be used (copied data folder) or the catalog is not open.</exception>
    /// <exception cref="UnsafePathException">The destination is not an acceptable path.</exception>
    public async Task<ExportResult> ExportAsync(ExportRequest request, string destinationPath, bool overwrite, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var destination = PathPolicy.Require(destinationPath, "export file");
        if (_protection.Classify(destination) == ProtectionKind.Critical)
        {
            throw new UnauthorizedAccessException("Metadata cannot be exported into a system folder.");
        }

        var identity = _identity.GetIdentity();
        if (!identity.IsUsable)
        {
            throw new InvalidOperationException("This device's identity must be renewed before metadata can be exported (the data folder appears to have been copied from another installation).");
        }

        if (!overwrite && File.Exists(destination))
        {
            throw new IOException($"'{destination}' already exists.");
        }

        var directory = Path.GetDirectoryName(destination) ?? throw new UnsafePathException("The export file needs a folder.");
        var temporary = Path.Combine(directory, "." + Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N")[..8] + ".partial");
        var stopwatch = Stopwatch.StartNew();
        await using var pages = await SelectionPages.CreateAsync(_catalog, request, cancellationToken);
        var selection = await SelectAsync(request, pages, progress, cancellationToken);
        var categories = request.Categories;
        if (!categories.HasFlag(PortableCategories.Locations))
        {
            categories &= ~PortableCategories.FolderPaths;
        }

        if (!categories.HasFlag(PortableCategories.Media))
        {
            categories &= ~PortableCategories.MediaLocation;
        }

        PortableManifest manifest;
        var exportId = Guid.NewGuid();
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024))
            {
                using var writer = PortablePackageWriter.Create(file);
                manifest = await WriteAsync(writer, request, pages, categories, selection, identity, progress, exportId, cancellationToken);
                await file.FlushAsync(cancellationToken);
                file.Flush(flushToDisk: true);
            }

            AfterWriteHook?.Invoke(temporary);
            progress?.Report(new SyncProgress(SyncPhase.Verifying, 0, manifest.RecordLines));
            await Task.Run(() =>
            {
                using var reader = PortablePackageReader.Open(temporary);
                var summary = PortablePackageValidator.Validate(reader, cancellationToken);
                if (summary.Manifest.PackageId != manifest.PackageId)
                {
                    throw new PortablePackageException(PackageProblem.IntegrityMismatch, "The written package could not be read back.");
                }
            }, cancellationToken);
            File.Move(temporary, destination, overwrite);
        }
        catch
        {
            TryDelete(temporary);
            await DiscardStagedAsync(exportId);
            throw;
        }

        // CHECK2-007: the package is in place, so what it says becomes this catalog's record of its last export. If this fails the export
        // still succeeded; a later import of a reply to it then asks instead of taking values silently (the safe direction).
        try
        {
            await _catalog.CommitExportedAsync(exportId, manifest.PackageId, request.Recipient == identity.DeviceId ? null : request.Recipient, CancellationToken.None);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The export ledger could not be updated for package {PackageId}", manifest.PackageId);
            await DiscardStagedAsync(exportId);
        }

        var length = new FileInfo(destination).Length;
        _logger.LogInformation("Exported metadata package {PackageId}: {Items} items, {Tags} tags, {Collections} collections, {Bytes} bytes in {Ms} ms (partial: {Partial})",
            manifest.PackageId, manifest.Counts.Items, manifest.Counts.Tags, manifest.Counts.Collections, length, stopwatch.ElapsedMilliseconds, manifest.Partial);
        return new ExportResult(destination, manifest, length, stopwatch.Elapsed);
    }

    private async Task DiscardStagedAsync(Guid exportId)
    {
        try
        {
            await _catalog.DiscardExportedAsync(exportId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Staged export values could not be removed; they are never read and are removed later");
        }
    }

    private async Task<PortableManifest> WriteAsync(PortablePackageWriter writer, ExportRequest request, SelectionPages pages, PortableCategories categories, Selection selection,
        DeviceIdentity identity, IProgress<SyncProgress>? progress, Guid exportId, CancellationToken ct)
    {
        foreach (var tag in (await _catalog.ReadTagsAsync(selection.Tags, ct)).OrderBy(t => t.Id.ToString("D"), StringComparer.Ordinal))
        {
            writer.Write(tag);
        }

        foreach (var collection in selection.Collections)
        {
            writer.Write(collection);
        }

        var excludedSources = new HashSet<Guid>(request.ExcludeSources);
        var sources = categories.HasFlag(PortableCategories.Locations)
            ? (await _catalog.ReadSourcesAsync(selection.Sources.Where(s => !excludedSources.Contains(s)).ToList(), categories.HasFlag(PortableCategories.FolderPaths), ct))
                .OrderBy(s => s.Id.ToString("D"), StringComparer.Ordinal).ToList()
            : [];
        foreach (var source in sources)
        {
            writer.Write(source);
        }

        // Pass 2: the item records. Items, tags or collections added since pass 1 are limited to the definitions already written, so
        // the package is always self-consistent.
        var universe = new HashSet<Guid>(selection.Collections.Where(c => !c.IsSmart).Select(c => c.Id));
        var tagUniverse = new HashSet<Guid>(selection.Tags);
        var writtenSources = new HashSet<Guid>(sources.Select(s => s.Id));
        long done = 0;
        pages.Rewind();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var refs = await pages.NextAsync(ct);
            if (refs.Count == 0)
            {
                break;
            }

            var items = await _catalog.ReadItemsAsync(refs.Select(r => r.Id).ToList(), categories, universe, excludedSources, ct);
            var staged = new List<(Guid, ExportedValues)>(items.Count);
            foreach (var item in items)
            {
                // CHECK2-007: what this export says about the item, exactly as written (the same values the importing device will record as
                // its base). Staged per page; it becomes the ledger only once the package is complete.
                staged.Add((item.Id, new ExportedValues(
                    SyncHash.Text(item.Name),
                    categories.HasFlag(PortableCategories.Descriptions) ? SyncHash.Text(item.Description) : null,
                    categories.HasFlag(PortableCategories.Favorites) ? item.Favorite : null,
                    categories.HasFlag(PortableCategories.Tags) ? item.Tags.Where(tagUniverse.Contains).ToHashSet() : null,
                    categories.HasFlag(PortableCategories.Collections) ? item.Collections.Where(universe.Contains).ToHashSet() : null)));
                writer.Write(item with
                {
                    Tags = item.Tags.Where(tagUniverse.Contains).ToList(),
                    Locations = item.Locations.Where(l => writtenSources.Contains(l.SourceId)).ToList(),
                    Base = item.Base is { } b ? b with
                    {
                        Tags = b.Tags?.Where(tagUniverse.Contains).ToList(),
                        Collections = b.Collections?.Where(universe.Contains).ToList(),
                    } : null,
                });
                done++;
            }

            await _catalog.StageExportedAsync(exportId, staged, ct);
            progress?.Report(new SyncProgress(SyncPhase.Writing, done, selection.Items));
            if (refs.Count < PageSize)
            {
                break;
            }
        }

        if (categories.HasFlag(PortableCategories.Tombstones))
        {
            foreach (var tombstone in (await _catalog.ReadTombstonesAsync(!request.IsPartial, ct)).Where(t => Included(t, categories))
                .OrderBy(PortablePackageWriter.OrderKey, StringComparer.Ordinal))
            {
                writer.Write(tombstone);
            }
        }

        return writer.Complete(new PortableManifest
        {
            PackageId = Guid.NewGuid(),
            CreatedUtc = _clock.UtcNow,
            OriginDeviceId = identity.DeviceId,
            OriginLabel = identity.Label,
            Sequence = _identity.NextExportSequence(),
            CatalogSchema = _database.SchemaVersion,
            AppVersion = typeof(MetadataExportService).Assembly.GetName().Version?.ToString(),
            Partial = request.IsPartial,
            Categories = categories,
            Counts = writer.Counts,
            RecordsSha256 = new string('0', 64),
            RecordsBytes = 0,
            RecordLines = 0,
        });
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "A temporary export file could not be removed");
        }
    }
}

/// <summary>
/// The selected items page by page, in ascending id order. The whole catalog is paged directly over the primary key; a filtered
/// selection is computed once by a single statement into a temporary id spool (16 bytes per item, deleted on close) and paged from
/// there, so both export passes see the same items and no page re-evaluates the filter (measured quadratic otherwise).
/// </summary>
internal sealed class SelectionPages : IAsyncDisposable
{
    private const int PageSize = 500;

    private readonly ISyncCatalog _catalog;
    private readonly ExportRequest _request;
    private readonly FileStream? _spool;
    private Guid? _after;
    private bool _done;

    private SelectionPages(ISyncCatalog catalog, ExportRequest request, FileStream? spool)
    {
        _catalog = catalog;
        _request = request;
        _spool = spool;
    }

    public static async Task<SelectionPages> CreateAsync(ISyncCatalog catalog, ExportRequest request, CancellationToken ct)
    {
        if (request.Filter is null)
        {
            return new SelectionPages(catalog, request, null);
        }

        var path = Path.Combine(Path.GetTempPath(), "archivex-selection-" + Guid.NewGuid().ToString("N") + ".ids");
        var spool = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
        try
        {
            await catalog.WriteSelectionAsync(request, spool, ct);
            await spool.FlushAsync(ct);
            return new SelectionPages(catalog, request, spool);
        }
        catch
        {
            await spool.DisposeAsync();
            throw;
        }
    }

    public void Rewind()
    {
        _after = null;
        _done = false;
        if (_spool is not null)
        {
            _spool.Position = 0;
        }
    }

    public async Task<IReadOnlyList<ExportItemRef>> NextAsync(CancellationToken ct)
    {
        if (_done)
        {
            return [];
        }

        if (_spool is null)
        {
            var page = await _catalog.ReadExportRefsAsync(_request, _after, PageSize, ct);
            _done = page.Count < PageSize;
            if (page.Count > 0)
            {
                _after = page[^1].Id;
            }

            return page;
        }

        var buffer = new byte[PageSize * 16];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await _spool.ReadAsync(buffer.AsMemory(read), ct)) > 0)
        {
            read += n;
        }

        var ids = new List<Guid>(read / 16);
        for (var i = 0; i + 16 <= read; i += 16)
        {
            ids.Add(new Guid(buffer.AsSpan(i, 16), bigEndian: true));
        }

        _done = ids.Count < PageSize;
        return ids.Count == 0 ? [] : await _catalog.ReadRefsAsync(ids, ct);
    }

    public ValueTask DisposeAsync() => _spool?.DisposeAsync() ?? ValueTask.CompletedTask;
}
