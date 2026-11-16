using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Integrity;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 8 stress and endurance tests. Opt-in: ARCHIVEX_STRESS=1 (ARCHIVEX_STRESS_SIZE sets the catalog size, default
/// 100,000; 500000 / 1000000 for the larger runs). Everything runs in isolated temporary libraries with synthetic records or
/// generated files — never the user's catalog. Each test records dataset size, runtime, peak memory, throughput and the
/// correctness checks it made (ARCHIVEX_PERF_OUT), and ends with a full database check.
/// </summary>
[Trait("Category", "Stress")]
public class StressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Size => Environment.GetEnvironmentVariable("ARCHIVEX_STRESS_SIZE") is { Length: > 0 } s
        ? int.Parse(s, CultureInfo.InvariantCulture)
        : 100_000;

    private static void SkipUnlessStress()
    {
        if (!Bench.Stress)
        {
            Assert.Skip("Stress test: set ARCHIVEX_STRESS=1 (and optionally ARCHIVEX_STRESS_SIZE). See docs/PERFORMANCE.md.");
        }
    }

    private static void Report(string test, int dataset, TimeSpan runtime, string throughput, string checks)
    {
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {test} | {dataset:N0} | {runtime.TotalSeconds:0.0} s | {Bench.PeakWorkingSetMiB()} MiB | {throughput} | {checks} |"));
    }

    private static void Header()
    {
        Bench.Line(string.Empty);
        Bench.Line($"### Stress tests ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        Bench.Line(string.Empty);
        Bench.Line("| Test | Dataset | Runtime | Peak working set (process) | Throughput / latency | Correctness and recovery |");
        Bench.Line("|---|---:|---:|---:|---|---|");
    }

    private static async Task AssertHealthyAsync(TestLibrary lib)
    {
        var check = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.NotEqual(HealthStatus.Error, check.Status);
    }

    [Fact]
    public async Task Repeated_initialization_keeps_memory_flat()
    {
        SkipUnlessStress();
        Header();
        var (dir, _) = await SyntheticCatalog.PrepareAsync(Size);
        using var _d = dir;
        var watch = Stopwatch.StartNew();
        var heaps = new List<long>();
        var opens = new List<double>();
        for (var i = 0; i < 40; i++)
        {
            var w = Stopwatch.StartNew();
            var lib = await TestLibrary.CreateAsync(dir);
            Assert.Equal(DatabaseState.Ready, lib.Database.State);
            Assert.True(await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct) > 0);
            opens.Add(w.Elapsed.TotalMilliseconds);
            lib.CloseKeepingFiles();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            heaps.Add(GC.GetTotalMemory(true));
        }

        var growth = (heaps[^1] - heaps[5]) / 1048576.0;
        var final = await TestLibrary.CreateAsync(dir);
        try
        {
            await AssertHealthyAsync(final);
        }
        finally
        {
            final.CloseKeepingFiles();
        }

        Report("40 × open + count + close", Size, watch.Elapsed,
            string.Create(CultureInfo.InvariantCulture, $"open+count p50 {Bench.Percentile(opens, 0.5):0.0} ms, p95 {Bench.Percentile(opens, 0.95):0.0} ms"),
            string.Create(CultureInfo.InvariantCulture, $"managed heap after GC: {heaps[5] / 1048576.0:0.0} → {heaps[^1] / 1048576.0:0.0} MiB (Δ {growth:+0.0;-0.0} MiB); full check OK"));
        Assert.True(growth < 20, $"Managed heap grew by {growth:0.0} MiB over 35 open/close cycles.");
    }

    [Fact]
    public async Task High_volume_metadata_updates_with_concurrent_searches()
    {
        SkipUnlessStress();
        Header();
        var (dir, _) = await SyntheticCatalog.PrepareAsync(Size);
        using var _d = dir;
        var lib = await TestLibrary.CreateAsync(dir);
        try
        {
            var catalog = lib.Catalog;
            var tag = await lib.Tags.CreateAsync("stress-tag", null, Ct);
            var ids = new List<Guid>();
            string? cursor = null;
            while (ids.Count < 20_000)
            {
                var page = await catalog.QueryItemsAsync(new ItemQuery { PageSize = 500, Sort = ItemSortField.Added, Cursor = cursor }, Ct);
                ids.AddRange(page.Items.Select(i => i.Id));
                cursor = page.NextCursor;
                if (cursor is null)
                {
                    break;
                }
            }

            // Readers search continuously while one writer tags, favorites and un-favorites 20,000 items in batches of 500.
            using var stop = new CancellationTokenSource();
            var latencies = new ConcurrentBag<double>();
            var readerErrors = new ConcurrentBag<Exception>();
            var readers = Enumerable.Range(0, 4).Select(r => Task.Run(async () =>
            {
                var n = 0;
                while (!stop.IsCancellationRequested)
                {
                    var w = Stopwatch.StartNew();
                    try
                    {
                        await catalog.QueryItemsAsync(new ItemQuery { Text = SyntheticCatalog.Words[(r * 7 + n++) % SyntheticCatalog.Words.Length], Sort = ItemSortField.Relevance }, stop.Token);
                        latencies.Add(w.Elapsed.TotalMilliseconds);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                    {
                        readerErrors.Add(ex);
                    }
                }
            })).ToArray();

            var watch = Stopwatch.StartNew();
            var writes = 0;
            foreach (var chunk in ids.Chunk(500))
            {
                await lib.Tags.AssignAsync(tag.Id, chunk, Ct);
                await catalog.SetFavoriteAsync(chunk, true, Ct);
                await catalog.SetFavoriteAsync(chunk, false, Ct);
                writes += 3 * chunk.Length;
            }

            var writeTime = watch.Elapsed;
            await stop.CancelAsync();
            await Task.WhenAll(readers);

            Assert.Empty(readerErrors);
            Assert.Equal(ids.Count, await catalog.CountItemsAsync(new ItemQuery { TagId = tag.Id }, Ct));
            Assert.Equal(ids.Count, (await lib.Tags.CountItemsAsync(Ct))[tag.Id]);
            Assert.Equal(ids.Count, await catalog.CountItemsAsync(new ItemQuery { Text = "stress-tag" }, Ct)); // search index updated
            await AssertHealthyAsync(lib);
            var l = latencies.ToList();
            Report("20,000 items × (tag + favorite + unfavorite), 4 concurrent search readers", Size, writeTime,
                string.Create(CultureInfo.InvariantCulture, $"{writes / writeTime.TotalSeconds:N0} item updates/s; search during writes p50 {Bench.Percentile(l, 0.5):0} ms, p95 {Bench.Percentile(l, 0.95):0} ms ({l.Count} searches)"),
                "no reader errors (WAL readers never blocked); tag count, tag filter and full-text tag search exact; full check OK");
        }
        finally
        {
            lib.CloseKeepingFiles();
        }
    }

    [Fact]
    public async Task Repeated_scan_cancellation_and_restart_converge_to_the_exact_catalog()
    {
        SkipUnlessStress();
        Header();
        using var lib = await HybridFixture.CreateLibraryAsync();
        var root = lib.Directory.Combine("tree");
        var files = SyntheticCatalog.WriteFileTree(root, 30_000, filesPerFolder: 40, nestedDepth: 30);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var scanner = lib.Get<IFolderScanner>();
        var rnd = new Random(3);
        var watch = Stopwatch.StartNew();
        var cancelled = 0;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(rnd.Next(20, 400)));
            try
            {
                var result = await scanner.ScanAsync(source.Id, null, cts.Token);
                cancelled += result.Outcome == ScanOutcome.Cancelled ? 1 : 0;
                // Never a partial "missing": cancelled walks do not reconcile.
                Assert.Equal(0, result.MarkedMissing);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                cancelled++; // cancelled before the walk started (while the scan session was being opened)
            }
        }

        var final = await scanner.ScanAsync(source.Id, null, Ct);
        Assert.Equal(ScanOutcome.Completed, final.Outcome);
        Assert.Equal(files, final.FilesSeen);
        Assert.Equal(files, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(0, final.MarkedMissing);
        using (var c = lib.Connections.Open())
        using (var command = c.CreateCommand())
        {
            command.CommandText = "SELECT count(*) FROM FileLocations WHERE kind = 2 AND availability <> 1";
            Assert.Equal(0L, (long)command.ExecuteScalar()!);
        }

        await AssertHealthyAsync(lib);
        Report($"15 scans cancelled at random times (20–400 ms), then a full scan", files, watch.Elapsed,
            $"{cancelled} of 15 actually cancelled before finishing",
            "final catalog = files on disk (no duplicates, none missing/unavailable); full check OK");
    }

    [Fact]
    public async Task Scan_memory_stays_bounded_while_indexing_100k_files()
    {
        SkipUnlessStress();
        Header();
        using var lib = await HybridFixture.CreateLibraryAsync();
        var root = lib.Directory.Combine("tree");
        var files = SyntheticCatalog.WriteFileTree(root, 100_000, filesPerFolder: 100);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        long peak = 0;
        using var sampling = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!sampling.IsCancellationRequested)
            {
                peak = Math.Max(peak, GC.GetTotalMemory(false));
                try
                {
                    await Task.Delay(20, sampling.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }, Ct);

        var watch = Stopwatch.StartNew();
        var result = await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        var time = watch.Elapsed;
        await sampling.CancelAsync();
        await sampler;
        Assert.Equal(files, result.Added);
        var peakMiB = (peak - before) / 1048576.0;
        await AssertHealthyAsync(lib);
        Report("initial scan, managed heap sampled every 20 ms", files, time,
            string.Create(CultureInfo.InvariantCulture, $"{files / time.TotalSeconds:N0} files/s"),
            string.Create(CultureInfo.InvariantCulture, $"managed heap above start: peak {peakMiB:0} MiB (bounded: batches of {Indexing.Scanning.FolderScanner.BatchSize}, one in flight); all files added; full check OK"));
        Assert.True(peakMiB < 256, $"Managed heap peaked {peakMiB:0} MiB above the start while scanning.");
    }
}
