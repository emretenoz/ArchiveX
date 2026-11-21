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

    public MetadataExportService(ISyncCatalog catalog, IDeviceIdentityStore identity, ILibraryDatabase database, IClock clock, ILogger<MetadataExportService> logger)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Test seam: runs after the package is written and before it is verified (fault injection).</summary>
    internal Action<string>? AfterWriteHook { get; set; }

    public async Task<ExportPreview> PreviewAsync(ExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var selection = await SelectAsync(request, null, cancellationToken);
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
    private async Task<Selection> SelectAsync(ExportRequest request, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var categories = request.Categories;
        var tags = new SortedSet<Guid>();
        var collections = new HashSet<Guid>();
        var sources = new SortedSet<Guid>();
        long items = 0;
        Guid? after = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await _catalog.ReadExportRefsAsync(request, after, PageSize, ct);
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

            after = page[^1].Id;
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

    /// <exception cref="InvalidOperationException">The device identity cannot be used (copied data folder) or the catalog is not open.</exception>
    /// <exception cref="UnsafePathException">The destination is not an acceptable path.</exception>
    public async Task<ExportResult> ExportAsync(ExportRequest request, string destinationPath, bool overwrite, IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var destination = PathPolicy.Require(destinationPath, "export file");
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
        var selection = await SelectAsync(request, progress, cancellationToken);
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
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024))
            {
                using var writer = PortablePackageWriter.Create(file);
                manifest = await WriteAsync(writer, request, categories, selection, identity, progress, cancellationToken);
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
            throw;
        }

        var length = new FileInfo(destination).Length;
        _logger.LogInformation("Exported metadata package {PackageId}: {Items} items, {Tags} tags, {Collections} collections, {Bytes} bytes in {Ms} ms (partial: {Partial})",
            manifest.PackageId, manifest.Counts.Items, manifest.Counts.Tags, manifest.Counts.Collections, length, stopwatch.ElapsedMilliseconds, manifest.Partial);
        return new ExportResult(destination, manifest, length, stopwatch.Elapsed);
    }

    private async Task<PortableManifest> WriteAsync(PortablePackageWriter writer, ExportRequest request, PortableCategories categories, Selection selection,
        DeviceIdentity identity, IProgress<SyncProgress>? progress, CancellationToken ct)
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
        Guid? after = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var refs = await _catalog.ReadExportRefsAsync(request, after, PageSize, ct);
            if (refs.Count == 0)
            {
                break;
            }

            var items = await _catalog.ReadItemsAsync(refs.Select(r => r.Id).ToList(), categories, universe, excludedSources, ct);
            foreach (var item in items)
            {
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

            progress?.Report(new SyncProgress(SyncPhase.Writing, done, selection.Items));
            if (refs.Count < PageSize)
            {
                break;
            }

            after = refs[^1].Id;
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
