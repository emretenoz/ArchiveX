using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sync;
using ArchiveX.Integration.Tests.Sync;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 16 measurements (opt-in, ARCHIVEX_BENCH=1; 500k/1M with ARCHIVEX_STRESS=1) on the Phase 8 synthetic catalogs: upgrade to
/// schema 10, export preview, full and partial export, validation, analysis and apply of an import into an empty catalog, a repeated
/// import (all unchanged), conflict detection and paging, and the longest apply transaction. Memory: peak working set of the test
/// process and the managed heap after a full collection.
/// </summary>
[Trait("Category", "Benchmark")]
public class SyncBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> Sizes() => [.. Bench.Sizes()];

    private static string N(double v) => v.ToString("N0", CultureInfo.InvariantCulture);

    private static long HeapMiB()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return GC.GetTotalMemory(true) / (1024 * 1024);
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Sync_at_scale(int items)
    {
        Bench.SkipUnlessEnabled();
        Bench.CurrentItems = items;
        var label = Bench.Size(items);
        Bench.Header($"Device sync — {label} items ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        Bench.Line("| Catalog | Scenario | ms | Result |");
        Bench.Line("|---|---|---:|---|");
        void Row(string scenario, double ms, string result) =>
            Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | {scenario} | {ms:F0} | {result} |"));

        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _d = dir;
        var open = Stopwatch.StartNew();
        var a = await TestLibrary.CreateAsync(dir);
        open.Stop();
        using var target = await TestLibrary.CreateAsync();
        try
        {
            Row($"open + upgrade to schema {a.Database.SchemaVersion}", open.Elapsed.TotalMilliseconds, string.Empty);
            var exporter = a.Get<MetadataExportService>();

            var watch = Stopwatch.StartNew();
            var preview = await exporter.PreviewAsync(new ExportRequest(), Ct);
            Row("export preview (whole catalog)", watch.Elapsed.TotalMilliseconds, $"{N(preview.Items)} items, {N(preview.Tags)} tags, {N(preview.Collections)} collections");

            var path = dir.Combine("full.axmeta");
            var baseHeap = HeapMiB();
            watch.Restart();
            var full = await exporter.ExportAsync(new ExportRequest(), path, false, null, Ct);
            watch.Stop();
            Row("export, default categories (write + read-back verification)", watch.Elapsed.TotalMilliseconds,
                $"{N(full.Manifest.Counts.Items)} items, {N(full.FileBytes / 1024)} KiB, {N(full.Manifest.Counts.Items / watch.Elapsed.TotalSeconds)} items/s, peak WS {Bench.PeakWorkingSetMiB()} MiB, heap {baseHeap}→{HeapMiB()} MiB");

            var tagged = new ExportRequest { Filter = new ItemQuery { TagId = SyntheticCatalog.TagId(0) } };
            watch.Restart();
            var partialPreview = await exporter.PreviewAsync(tagged, Ct);
            Row("partial preview (most common tag)", watch.Elapsed.TotalMilliseconds, $"{N(partialPreview.Items)} selected, {N(partialPreview.ExcludedItems)} left out");
            watch.Restart();
            var partial = await exporter.ExportAsync(tagged, dir.Combine("partial.axmeta"), false, null, Ct);
            Row("partial export (most common tag)", watch.Elapsed.TotalMilliseconds, $"{N(partial.Manifest.Counts.Items)} items, {N(partial.FileBytes / 1024)} KiB");

            watch.Restart();
            using (var reader = PortablePackageReader.Open(path))
            {
                PortablePackageValidator.Validate(reader, Ct);
            }

            Row("full validation pass (checksum, structure, references)", watch.Elapsed.TotalMilliseconds, $"{N(full.Manifest.RecordLines / watch.Elapsed.TotalSeconds)} records/s");

            // Import into an empty catalog: copy + validation + analysis, then apply (batches of 500, each with its cursor).
            var importer = target.Get<MetadataImportService>();
            baseHeap = HeapMiB();
            watch.Restart();
            var review = await importer.OpenAsync(path, null, Ct);
            Row("import: copy, validate and analyse (empty catalog)", watch.Elapsed.TotalMilliseconds,
                $"{N(review.Counters.ItemsCreated)} to create, {review.UnresolvedConflicts} conflicts, {N(review.Manifest.Counts.Items / watch.Elapsed.TotalSeconds)} items/s, peak WS {Bench.PeakWorkingSetMiB()} MiB");
            var batchTimes = new List<double>();
            var last = Stopwatch.StartNew();
            importer.AfterBatchHook = _ =>
            {
                batchTimes.Add(last.Elapsed.TotalMilliseconds);
                last.Restart();
            };
            watch.Restart();
            last.Restart();
            var applied = await importer.ApplyAsync(review.Import.Id, null, Ct);
            watch.Stop();
            importer.AfterBatchHook = null;
            Row("import: apply (new items, tags, memberships, search index)", watch.Elapsed.TotalMilliseconds,
                $"{N(applied.ItemsCreated)} created, {N(applied.ItemsCreated / watch.Elapsed.TotalSeconds)} items/s, {batchTimes.Count} batches, longest batch {batchTimes.DefaultIfEmpty(0).Max():F0} ms, median {Median(batchTimes):F0} ms, heap {baseHeap}→{HeapMiB()} MiB");

            // The same package again: every record compares as unchanged (metadata comparison at full size).
            watch.Restart();
            var again = await importer.OpenAsync(path, null, Ct);
            Row("re-import of the same package: analysis (all unchanged)", watch.Elapsed.TotalMilliseconds, $"{N(again.Counters.ItemsSame)} identical, {again.Counters.Conflicts} conflicts");
            watch.Restart();
            await importer.ApplyAsync(again.Import.Id, null, Ct);
            Row("re-import: apply (bases only)", watch.Elapsed.TotalMilliseconds, string.Empty);

            // Conflicts: 1 % of the items edited differently on both sides.
            var edited = Math.Max(1, items / 100);
            using (var c = a.Connections.Open())
            {
                SyncKit.Exec(c, "UPDATE LibraryItems SET description = 'A ' || id WHERE rowid % 100 = 7 AND trashed_utc IS NULL");
            }

            var conflictPath = dir.Combine("conflicts.axmeta");
            await exporter.ExportAsync(new ExportRequest(), conflictPath, false, null, Ct);
            using (var c = target.Connections.Open())
            {
                // the same items as in A (ids are shared after the first import)
                SyncKit.Exec(c, "ATTACH DATABASE $p AS src", ("$p", a.Paths.DatabaseFile));
                SyncKit.Exec(c, "UPDATE LibraryItems SET description = 'B ' || id WHERE id IN (SELECT id FROM src.LibraryItems WHERE description LIKE 'A %')");
                SyncKit.Exec(c, "DETACH DATABASE src");
            }

            watch.Restart();
            var conflicted = await importer.OpenAsync(conflictPath, null, Ct);
            Row("conflict detection: analysis", watch.Elapsed.TotalMilliseconds, $"{N(conflicted.Counters.Conflicts)} conflicts (~{N(edited)} expected)");
            watch.Restart();
            var page = await importer.GetConflictsAsync(conflicted.Import.Id, null, 0, 100, Ct);
            Row("conflict preview: first page of 100", watch.Elapsed.TotalMilliseconds, $"{page.Count} rows");
            watch.Restart();
            var lastPage = await importer.GetConflictsAsync(conflicted.Import.Id, null, Math.Max(0, conflicted.Counters.Conflicts - 100), 100, Ct);
            Row("conflict preview: last page (keyset)", watch.Elapsed.TotalMilliseconds, $"{lastPage.Count} rows");
            watch.Restart();
            var resolved = await importer.ResolveAsync(conflicted.Import.Id, ConflictResolution.KeepLocal, null, null, false, Ct);
            Row("resolve all conflicts (keep local)", watch.Elapsed.TotalMilliseconds, $"{N(resolved)} decisions");
            watch.Restart();
            var conflictApply = await importer.ApplyAsync(conflicted.Import.Id, null, Ct);
            Row("apply after resolution", watch.Elapsed.TotalMilliseconds, $"{N(conflictApply.ConflictsApplied)} decisions applied, {N(conflictApply.ChangedSinceReview)} changed since review");
        }
        finally
        {
            a.CloseKeepingFiles();
        }
    }

    /// <summary>Filtered (partial) export only: preview and export by the most common tag and by favorites.</summary>
    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Partial_export_at_scale(int items)
    {
        Bench.SkipUnlessEnabled();
        Bench.CurrentItems = items;
        var label = Bench.Size(items);
        Bench.Header($"Device sync, partial export — {label} items ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _d = dir;
        var a = await TestLibrary.CreateAsync(dir);
        try
        {
            var exporter = a.Get<MetadataExportService>();
            foreach (var (name, filter) in new[] { ("most common tag", new ItemQuery { TagId = SyntheticCatalog.TagId(0) }), ("favorites", new ItemQuery { FavoritesOnly = true }) })
            {
                var request = new ExportRequest { Filter = filter };
                var watch = Stopwatch.StartNew();
                var preview = await exporter.PreviewAsync(request, Ct);
                var previewMs = watch.Elapsed.TotalMilliseconds;
                watch.Restart();
                var result = await exporter.ExportAsync(request, dir.Combine(name.Replace(' ', '-') + ".axmeta"), false, null, Ct);
                Bench.Line(string.Create(CultureInfo.InvariantCulture,
                    $"| {label} | partial ({name}): preview {previewMs:F0} ms, export {watch.Elapsed.TotalMilliseconds:F0} ms | {N(result.Manifest.Counts.Items)} of {N(preview.Items + preview.ExcludedItems)} items |"));
            }
        }
        finally
        {
            a.CloseKeepingFiles();
        }
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }
}
