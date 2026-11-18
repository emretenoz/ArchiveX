using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using ArchiveX.Application.Preview;
using ArchiveX.Domain.Library;
using ArchiveX.Preview.Detection;
using ArchiveX.Preview.Imaging;
using ArchiveX.Preview.Isolation;
using ArchiveX.Tests.Support;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 13.1 decoder-worker latencies (opt-in, ARCHIVEX_BENCH=1; docs/PERFORMANCE.md §17): cold start of a restricted worker,
/// warm thumbnail and preview latency through the worker against the same decode in-process, restart after a crash-equivalent
/// (worker killed), and a 2,000-thumbnail burst with the default pool size.
/// </summary>
[Trait("Category", "Benchmark")]
public class WorkerBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Decoder_worker_latency_and_throughput()
    {
        Bench.SkipUnlessEnabled();
        Bench.Header($"Phase 13.1 decoder worker ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} logical CPUs, {Bench.Placement()})");
        using var dir = new TestDirectory();
        var photo = await WriteJpegAsync(dir.Combine("photo.jpg"), 4000, 3000);
        var small = await WriteJpegAsync(dir.Combine("small.jpg"), 1024, 768);
        var limits = PreviewLimits.Default;
        var direct = new ImagePreviewProvider(limits);

        // Cold start: a new pool each time (process creation, low-integrity token, job, handshake) + the first thumbnail.
        var cold = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            using var pool = new MediaWorkerPool(new MediaWorkerOptions());
            var w = Stopwatch.StartNew();
            await new IsolatedImageProvider(pool, limits).CreateThumbnailAsync(small.Source, small.Type, 256, Ct);
            cold.Add(w.Elapsed.TotalMilliseconds);
        }

        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| worker | cold start + first 256 px thumbnail (1024×768 JPEG), 5 runs | {Bench.Percentile(cold, 0.5):0.0} | | {cold.Max():0.0} | | |"));

        using (var pool = new MediaWorkerPool(new MediaWorkerOptions()))
        {
            var isolated = new IsolatedImageProvider(pool, limits);
            foreach (var (name, file) in new[] { ("1024×768", small), ("4000×3000", photo) })
            {
                await Bench.MeasureAsync("in-process", $"256 px thumbnail ({name} JPEG)", 30,
                    async () => (await direct.CreateThumbnailAsync(file.Source, file.Type, 256, Ct)).Width.ToString(CultureInfo.InvariantCulture), warmup: 3);
                await Bench.MeasureAsync("worker", $"256 px thumbnail ({name} JPEG), warm worker", 30,
                    async () => (await isolated.CreateThumbnailAsync(file.Source, file.Type, 256, Ct)).Width.ToString(CultureInfo.InvariantCulture), warmup: 3);
            }

            await Bench.MeasureAsync("in-process", "preview open (4000×3000 JPEG → ≤ 4096 px)", 15, async () =>
            {
                await using var s = await direct.OpenAsync(photo.Source, photo.Type, PreviewOptions.Default, Ct);
                return null;
            }, warmup: 2);
            await Bench.MeasureAsync("worker", "preview open (4000×3000 JPEG → ≤ 4096 px), warm worker", 15, async () =>
            {
                await using var s = await isolated.OpenAsync(photo.Source, photo.Type, PreviewOptions.Default, Ct);
                return null;
            }, warmup: 2);

            // Restart: the idle worker is killed (as after a crash); the next request starts a new one.
            var restart = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                foreach (var pid in pool.WorkerProcessIds)
                {
                    using var p = Process.GetProcessById(pid);
                    p.Kill();
                    await p.WaitForExitAsync(Ct);
                }

                var w = Stopwatch.StartNew();
                await isolated.CreateThumbnailAsync(small.Source, small.Type, 256, Ct);
                restart.Add(w.Elapsed.TotalMilliseconds);
            }

            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| worker | request after the worker died (restart + thumbnail), 5 runs | {Bench.Percentile(restart, 0.5):0.0} | | {restart.Max():0.0} | | |"));
        }

        // Burst: 2,000 thumbnails of one file, parallelism 8 (the thumbnail service's own bound), default pool size.
        foreach (var mode in new[] { "in-process", "worker" })
        {
            using var pool = new MediaWorkerPool(new MediaWorkerOptions());
            IThumbnailProvider provider = mode == "worker" ? new IsolatedImageProvider(pool, limits) : direct;
            await provider.CreateThumbnailAsync(small.Source, small.Type, 256, Ct);
            GC.Collect();
            var before = Bench.PeakWorkingSetMiB();
            var w = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, 2000), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
                async (_, ct) => await provider.CreateThumbnailAsync(small.Source, small.Type, 256, ct));
            w.Stop();
            var s = pool.Statistics;
            var extra = mode == "worker" ? string.Create(CultureInfo.InvariantCulture, $"; workers {s.Started}, peak worker commit {s.PeakWorkerMemoryBytes / 1048576} MiB") : "";
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {mode} | 2,000 × 256 px thumbnails, 8 parallel | {w.Elapsed.TotalMilliseconds:0} | | | | {2000 / w.Elapsed.TotalSeconds:N0}/s; ArchiveX peak WS {before}→{Bench.PeakWorkingSetMiB()} MiB{extra} |"));
        }
    }

    private static async Task<(PreviewSource Source, FileTypeInfo Type)> WriteJpegAsync(string path, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        var random = new Random(width);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var x = i / 4 % width;
            var y = i / 4 / width;
            pixels[i] = (byte)(x * 255 / width);
            pixels[i + 1] = (byte)(y * 255 / height);
            pixels[i + 2] = (byte)random.Next(256);
            pixels[i + 3] = 255;
        }

        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        var bytes = new byte[memory.Size];
        await memory.GetInputStreamAt(0).ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        await File.WriteAllBytesAsync(path, bytes, Ct);

        var info = new FileInfo(path);
        var lastWrite = DateTimeOffset.FromUnixTimeMilliseconds(new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds());
        var source = new PreviewSource
        {
            ItemId = Guid.NewGuid(),
            DisplayName = info.Name,
            Extension = LibraryItem.ExtensionOf(info.Name),
            Path = path,
            LocationId = Guid.NewGuid(),
            Kind = StorageKind.Referenced,
            Length = info.Length,
            LastWriteUtc = lastWrite,
            CheckedUtc = DateTimeOffset.UtcNow,
            ContentIdentity = "bench:" + path,
        };
        return (source, await new FileTypeDetector().DetectAsync(path, source.Extension, Ct));
    }
}
