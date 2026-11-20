using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Domain.Search;
using ArchiveX.Indexing;
using ArchiveX.Indexing.Scanning;
using ArchiveX.Infrastructure.Storage;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 15 measurements (opt-in, ARCHIVEX_BENCH=1; 500k/1M with ARCHIVEX_STRESS=1), on the synthetic catalogs of Phase 8 (one
/// referenced source holding about 70 % of the items) and on generated file trees in %TEMP% — never the user's drives or shares:
/// upgrade to schema 8, offline propagation and reconnection of a whole source, the sources list, location lookups and searches
/// while a source is offline, the path rewrite of a drive-letter change, storage probes, and folder scans through the native
/// listing, the .NET enumerator and the loopback administrative share.
/// </summary>
[Trait("Category", "Benchmark")]
public class MultiStorageBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<int> Sizes() => [.. Bench.Sizes()];

    [Theory]
    [MemberData(nameof(Sizes))]
    public async Task Source_availability_at_scale(int items)
    {
        Bench.SkipUnlessEnabled();
        Bench.CurrentItems = items;
        var label = Bench.Size(items);
        Bench.Header($"Multi-storage catalog operations — {label} items ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC)");
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _d = dir;

        var open = Stopwatch.StartNew();
        using var lib = await TestLibrary.CreateAsync(dir);
        open.Stop();
        Bench.Line($"| {label} | open + upgrade to schema {lib.Database.SchemaVersion} (pre-migration backup included) | {open.ElapsedMilliseconds} | | | | |");

        var states = lib.Get<ISourceStateStore>();
        var sources = lib.Get<ISourceService>();
        var source = SyntheticCatalog.SourceId;
        long locations;
        using (var c = lib.Connections.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT count(*) FROM FileLocations WHERE source_id = $s";
            cmd.Parameters.AddWithValue("$s", source.ToString("D"));
            locations = (long)cmd.ExecuteScalar()!;
        }

        for (var cycle = 1; cycle <= 2; cycle++)
        {
            long changed = 0;
            var concurrent = new List<double>();
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var w = Stopwatch.StartNew();
                    await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 100 }, CancellationToken.None);
                    concurrent.Add(w.Elapsed.TotalMilliseconds);
                    await Task.Delay(20, CancellationToken.None);
                }
            }, CancellationToken.None);
            var watch = Stopwatch.StartNew();
            changed = await states.SetLocationAvailabilityAsync(source, [AvailabilityStatus.Available, AvailabilityStatus.Unknown, AvailabilityStatus.Inaccessible],
                AvailabilityStatus.Offline, Ct);
            watch.Stop();
            await stop.CancelAsync();
            await reader;
            Assert.Equal(locations, changed);
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | drive unplugged: {changed:N0} locations → Offline (batches of {Infrastructure.Catalog.SqliteSourceService.AvailabilityBatchSize:N0}, cycle {cycle}) | {watch.ElapsedMilliseconds} | | | | {changed / Math.Max(watch.Elapsed.TotalSeconds, 0.001):N0} locations/s; first-page query while it runs: p95 {P95(concurrent):N0} ms, max {(concurrent.Count == 0 ? 0 : concurrent.Max()):N0} ms ({concurrent.Count} queries) |"));

            await Bench.MeasureAsync(label, "search while the source is offline (word, first page + count)", 5, async _ =>
            {
                var query = new ItemQuery { Text = SyntheticCatalog.Words[3], PageSize = 100 };
                var page = await lib.Catalog.QueryItemsAsync(query, Ct);
                var count = await lib.Catalog.CountItemsAsync(query, Ct);
                return $"{page.Items.Count} on page, {count:N0} total";
            });
            await Bench.MeasureAsync(label, "count availability:offline", 3, async _ =>
            {
                var count = await lib.Catalog.CountItemsAsync(new ItemQuery { Where = SearchSyntax.Parse("availability:offline").Expression }, Ct);
                return $"{count:N0}";
            });

            watch.Restart();
            var lifted = await states.SetLocationAvailabilityAsync(source, [AvailabilityStatus.Offline], AvailabilityStatus.Available, Ct);
            watch.Stop();
            Assert.Equal(locations, lifted);
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | drive reconnected: {lifted:N0} locations → Available (cycle {cycle}) | {watch.ElapsedMilliseconds} | | | | {lifted / Math.Max(watch.Elapsed.TotalSeconds, 0.001):N0} locations/s |"));
        }

        await Bench.MeasureAsync(label, "sources list with item counts and sizes", 3, async _ =>
            $"{(await sources.ListAsync(Ct)).Count} source(s)");
        await Bench.MeasureAsync(label, "sources list without counts (monitor tick, filters)", 10, async _ =>
            $"{(await sources.ListSourcesAsync(Ct)).Count} source(s)");

        var ids = (await lib.Catalog.QueryItemsAsync(new ItemQuery { PageSize = 100 }, Ct)).Items.Select(i => i.Id).ToArray();
        await Bench.MeasureAsync(label, "file location lookup (100 items, one by one)", 3, async _ =>
        {
            var n = 0;
            foreach (var id in ids)
            {
                n += (await lib.Catalog.GetLocationsAsync(id, Ct)).Count;
            }

            return $"{n} locations";
        });

        if (items <= 100_000 || Bench.Stress)
        {
            // Drive-letter change: catalogued paths are rewritten (and the items' search documents reindexed) in short batches.
            await states.BeginRelocationAsync(source, @"Q:\SyntheticArchive", new StorageIdentity { VolumeSerial = 1 }, @"Q:\", automatic: false, Ct);
            var batches = new List<double>();
            var total = Stopwatch.StartNew();
            long rewritten = 0;
            while (true)
            {
                var w = Stopwatch.StartNew();
                var n = await states.RelocateBatchAsync(source, SqliteRelocationBatch, Ct);
                batches.Add(w.Elapsed.TotalMilliseconds);
                if (n == 0)
                {
                    break;
                }

                rewritten += n;
            }

            total.Stop();
            Assert.Equal(locations, rewritten);
            Assert.Null((await sources.GetAsync(source, Ct))!.RelocatingFrom);
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | drive-letter change: rewrite {rewritten:N0} paths + search documents | {total.ElapsedMilliseconds} | | | | batches of {SqliteRelocationBatch:N0}: p95 {P95(batches):N0} ms, max {batches.Max():N0} ms (one transaction each); {rewritten / Math.Max(total.Elapsed.TotalSeconds, 0.001):N0} paths/s |"));
            var found = await lib.Catalog.QueryItemsAsync(new ItemQuery { Text = "SyntheticArchive", PageSize = 1 }, Ct);
            Assert.NotEmpty(found.Items);
        }

        Bench.Line($"| {label} | peak working set | | | | | {Bench.PeakWorkingSetMiB()} MiB |");
        Bench.CurrentItems = null;
    }

    private const int SqliteRelocationBatch = Infrastructure.Catalog.SqliteSourceService.RelocationBatchSize;

    [Fact]
    public async Task Storage_probes_and_scans_by_listing_method_and_storage_path()
    {
        Bench.SkipUnlessEnabled();
        var files = Bench.Stress ? 100_000 : 20_000;
        var label = Bench.Size(files) + " files";
        Bench.Header($"Storage probes and folder scans — generated files in %TEMP% ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC; NVMe SSD, OS cache warm after generation)");

        using var dir = new TestDirectory();
        var tree = dir.Combine("tree");
        var written = SyntheticCatalog.WriteFileTree(tree, files, filesPerFolder: 50);
        var inspector = new WindowsStorageInspector(NullLogger<WindowsStorageInspector>.Instance);

        await Bench.MeasureAsync("probe", "local folder (identity, capacity, facts)", 20, async _ => (await inspector.ProbeAsync(tree, Ct)).Reachability.ToString());
        if (WindowsStorageInspectorFreeLetter() is { } letter)
        {
            await Bench.MeasureAsync("probe", $"unused drive letter {letter}: (absent volume)", 20, async _ => (await inspector.ProbeAsync($@"{letter}:\x", Ct)).Reachability.ToString());
        }

        var unc = LoopbackShare.ToUnc(tree);
        if (unc is not null)
        {
            await Bench.MeasureAsync("probe", @"loopback share \\localhost\C$ (SMB redirector)", 20, async _ => (await inspector.ProbeAsync(unc, Ct)).Reachability.ToString());
        }
        else
        {
            Bench.Line("| probe | loopback share | — | — | — | — | skipped: " + LoopbackShare.SkipReason + " |");
        }

        using (var hung = new ManualResetEventSlim())
        {
            var slow = new WindowsStorageInspector(NullLogger<WindowsStorageInspector>.Instance)
            {
                ProbeOverride = (_, c) =>
                {
                    hung.Wait(TimeSpan.FromSeconds(30));
                    return new StorageProbe(StorageReachability.Reachable, StorageIdentity.None, new StorageFacts { Class = c });
                },
            };
            var w = Stopwatch.StartNew();
            var probe = await slow.ProbeAsync(@"\\silent-server\share", Ct);
            w.Stop();
            hung.Set();
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| probe | hung network folder (simulated; network timeout {StorageTimeouts.Network.TotalSeconds:0} s) | {w.ElapsedMilliseconds} | | | | {probe.Reachability}: the wait is bounded by the class timeout |"));
        }

        await ScanAsync(label, written, tree, native: true, "local NTFS, native listing with file IDs");
        await ScanAsync(label, written, tree, native: false, "local NTFS, .NET enumerator (no file IDs)");
        if (unc is not null)
        {
            await ScanAsync(label, written, unc, native: true, @"loopback share \\localhost\C$ (no file IDs)");
        }

        Bench.Line($"| {label} | peak working set | | | | | {Bench.PeakWorkingSetMiB()} MiB |");
    }

    private static async Task ScanAsync(string label, int written, string root, bool native, string how)
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var scanner = (FolderScanner)lib.Get<IFolderScanner>();
        scanner.DisableNativeListing = !native;
        ScanResult? result = null;
        await Bench.MeasureAsync(label, $"initial scan — {how}", 1, async _ =>
        {
            result = await scanner.ScanAsync(source.Id, null, Ct);
            return $"{result.FilesSeen / result.Duration.TotalSeconds:N0} files/s";
        }, warmup: 0);
        Assert.Equal(written, result!.Added);
        await Bench.MeasureAsync(label, $"rescan, nothing changed — {how}", 3, async _ =>
        {
            result = await scanner.ScanAsync(source.Id, null, Ct);
            Assert.Equal(0, result.Added + result.Updated + result.MarkedMissing);
            return $"{result.FilesSeen / result.Duration.TotalSeconds:N0} files/s";
        }, warmup: 0);
    }

    private static char? WindowsStorageInspectorFreeLetter()
    {
        var used = new HashSet<char>(DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])));
        for (var c = 'Z'; c >= 'M'; c--)
        {
            if (!used.Contains(c))
            {
                return c;
            }
        }

        return null;
    }

    private static double P95(List<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
    }
}
