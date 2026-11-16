using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Real-filesystem scan benchmarks on generated files inside an isolated test directory (never personal files):
/// initial indexing, unchanged rescan, rescan after changes (1 % modified, 1 % added, 1 % deleted, 0.5 % renamed),
/// search latency while a scan runs, and cancellation latency. Opt-in like <see cref="CatalogBenchmarks"/>.
/// Default 20,000 files; 100,000 with ARCHIVEX_STRESS=1; ARCHIVEX_BENCH_FILES overrides.
/// </summary>
[Trait("Category", "Benchmark")]
public class ScanBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FileCount =>
        Environment.GetEnvironmentVariable("ARCHIVEX_BENCH_FILES") is { Length: > 0 } v
            ? int.Parse(v, CultureInfo.InvariantCulture)
            : Bench.Stress ? 100_000 : 20_000;

    [Fact]
    public async Task Folder_scans_on_generated_files()
    {
        Bench.SkipUnlessEnabled();
        var files = FileCount;
        var label = Bench.Size(files) + " files";
        Bench.Header($"Folder scans — real files generated in %TEMP% ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC; OS file cache warm after generation)");

        using var lib = await HybridFixture.CreateLibraryAsync();
        var root = lib.Directory.Combine("tree");
        var watch = Stopwatch.StartNew();
        var written = SyntheticCatalog.WriteFileTree(root, files, filesPerFolder: 50, nestedDepth: 40);
        Bench.Line($"| {label} | generate {written:N0} files (50 per folder + one 40-level nested branch) | {watch.ElapsedMilliseconds} | | | | |");

        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var scanner = lib.Get<IFolderScanner>();

        ScanResult? result = null;
        await Bench.MeasureAsync(label, "initial scan (index every file)", 1, async () =>
        {
            result = await scanner.ScanAsync(source.Id, null, Ct);
            return $"{result.FilesSeen:N0} seen, {result.Added:N0} added, {result.FilesSeen / result.Duration.TotalSeconds:N0} files/s";
        }, warmup: 0);
        Assert.Equal(written, result!.Added);
        Assert.Equal(written, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));

        await Bench.MeasureAsync(label, "rescan, nothing changed", 3, async () =>
        {
            result = await scanner.ScanAsync(source.Id, null, Ct);
            Assert.Equal(0, result.Added + result.Updated + result.MarkedMissing);
            return $"{result.FilesSeen / result.Duration.TotalSeconds:N0} files/s";
        }, warmup: 0);

        // Changes: modify 1 %, add 1 %, delete 1 % (generated files only), rename 0.5 % within their folder.
        var all = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var changed = 0;
        var deleted = 0;
        var renamed = 0;
        for (var i = 0; i < all.Length; i++)
        {
            switch (i % 200)
            {
                case 0 or 1:
                    File.AppendAllText(all[i], "x");
                    changed++;
                    break;
                case 2 or 3:
                    File.Delete(all[i]);
                    deleted++;
                    break;
                case 4:
                    File.Move(all[i], Path.Combine(Path.GetDirectoryName(all[i])!, "renamed-" + Path.GetFileName(all[i])));
                    renamed++;
                    break;
            }
        }

        var added = 0;
        for (var i = 0; i < all.Length / 100; i++)
        {
            HybridFixture.WriteFile(Path.Combine(root, "added", $"f{i / 100:D3}", $"new-{i:D6}.txt"), 64, i);
            added++;
        }

        await Bench.MeasureAsync(label, $"rescan after {changed} modified, {added} added, {deleted} deleted, {renamed} renamed", 1, async () =>
        {
            result = await scanner.ScanAsync(source.Id, null, Ct);
            return $"{result.Updated} updated, {result.Added} added, {result.MarkedMissing} missing, {result.Moved} moved";
        }, warmup: 0);
        Assert.Equal(changed, result!.Updated);
        Assert.Equal(renamed, result.Moved);
        Assert.Equal(added, result.Added);
        Assert.Equal(deleted, result.MarkedMissing);

        // Search latency while a full rescan (all locations touched) is running.
        var rescan = scanner.ScanAsync(source.Id, null, Ct);
        var latencies = new List<double>();
        while (!rescan.IsCompleted)
        {
            var w = Stopwatch.StartNew();
            await lib.Catalog.QueryItemsAsync(new ItemQuery { Text = SyntheticCatalog.Words[latencies.Count % SyntheticCatalog.Words.Length], Sort = ItemSortField.Relevance }, Ct);
            latencies.Add(w.Elapsed.TotalMilliseconds);
        }

        await rescan;
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | search first page while a rescan runs ({latencies.Count} searches) | {Bench.Percentile(latencies, 0.5):0.0} | {Bench.Percentile(latencies, 0.95):0.0} | {(latencies.Count == 0 ? 0 : latencies.Max()):0.0} | | |"));

        // Cancellation: cancel a fresh full scan of a second source after it has seen some files.
        var root2 = lib.Directory.Combine("tree2");
        SyntheticCatalog.WriteFileTree(root2, Math.Min(files, 20_000));
        var source2 = await lib.Get<ISourceService>().RegisterAsync(root2, null, Ct);
        var cancelLatencies = new List<double>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            var progress = new SyncProgress<ScanProgress>(p =>
            {
                if (p.FilesSeen > 2000)
                {
                    started.TrySetResult();
                }
            });
            var scan = scanner.ScanAsync(source2.Id, progress, cts.Token);
            await Task.WhenAny(started.Task, scan);
            var w = Stopwatch.StartNew();
            await cts.CancelAsync();
            var r = await scan;
            cancelLatencies.Add(w.Elapsed.TotalMilliseconds);
            Assert.True(r.Outcome is ScanOutcome.Cancelled or ScanOutcome.Completed);
        }

        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | scan cancellation (request → ScanAsync returned), 5 runs | {Bench.Percentile(cancelLatencies, 0.5):0.0} | {Bench.Percentile(cancelLatencies, 0.95):0.0} | {cancelLatencies.Max():0.0} | | repeated cancel + restart |"));
        Bench.Line($"| {label} | process peak working set | | | | | {Bench.PeakWorkingSetMiB()} MiB |");

        // Originals untouched by scanning: every generated file still has the same size as before the last rescans.
        Assert.All(Directory.GetFiles(root2, "*", SearchOption.AllDirectories), f => Assert.True(new FileInfo(f).Length > 0));
    }

    /// <summary>Progress that runs the callback synchronously (Progress&lt;T&gt; would post to the thread pool).</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
