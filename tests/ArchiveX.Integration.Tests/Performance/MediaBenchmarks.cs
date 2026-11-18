using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Media;
using ArchiveX.Application.Search;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Search;
using ArchiveX.Indexing;
using ArchiveX.Preview;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 13 benchmarks (opt-in, ARCHIVEX_BENCH=1; ARCHIVEX_STRESS=1 for 100k files and the 1M catalog; docs/PERFORMANCE.md §16):
/// <list type="number">
/// <item>Media analysis throughput through the real job (folder scan, then the MediaAnalysis job: detection, metadata, WIC/Media
/// Foundation, fingerprints, saving, grouping) on real files: 1,000 distinct generated files (JPEG, PNG, WAV, tagged MP3) exposed
/// as N items through NTFS hard links (no extra disk; every item is analysed separately, OS file cache warm). Then the unchanged
/// re-run that start-up triggers, and peak working set.</item>
/// <item>Search with media conditions, visual-similarity lookup and grouping on the synthetic catalogs with one synthetic MediaInfo
/// row per item (random facts and fingerprints, inserted by SQL).</item>
/// </list>
/// </summary>
[Trait("Category", "Benchmark")]
public class MediaBenchmarks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [Theory]
    [InlineData(MediaDecoding.Worker)]
    [InlineData(MediaDecoding.InProcess)]
    public async Task Media_analysis_throughput_on_real_files(MediaDecoding decoding)
    {
        Bench.SkipUnlessEnabled();
        var count = Bench.Stress ? 100_000 : 10_000;
        var label = Bench.Size(count) + " files, " + (decoding == MediaDecoding.Worker ? "worker" : "in-process");
        Bench.Header($"Phase 13.1 media analysis ({decoding}) — real files via hard links ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} logical CPUs, {Bench.Placement()})");

        using var lib = await TestLibrary.CreateAsync(s => s.AddArchiveXStorage().AddArchiveXIndexing().AddArchiveXPreview(decoding));
        var bases = lib.Directory.Combine("bases");
        var root = lib.Directory.Combine("media");
        var watch = Stopwatch.StartNew();
        var distinct = await WriteBasesAsync(bases);
        for (var i = 0; i < count; i++)
        {
            var source = distinct[i % distinct.Count];
            var folder = Path.Combine(root, (i / 500).ToString("D4", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(folder);
            var link = Path.Combine(folder, $"m{i:D6}{Path.GetExtension(source)}");
            if (!CreateHardLink(link, source, IntPtr.Zero))
            {
                Assert.Skip("Hard links are not available on this volume: " + Marshal.GetLastWin32Error());
            }
        }

        Bench.Line($"| {label} | generate {distinct.Count} distinct files + {count:N0} hard links | {watch.ElapsedMilliseconds} | | | | |");
        var sourceRecord = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var scan = await lib.Get<IFolderScanner>().ScanAsync(sourceRecord.Id, null, Ct);
        Assert.Equal(count, scan.Added);

        var scheduler = lib.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        GC.Collect();
        var before = Bench.PeakWorkingSetMiB();
        foreach (var (name, mode) in new[] { ("first analysis (every file)", MediaAnalysisMode.Analyze), ("re-run, nothing changed (start-up case)", MediaAnalysisMode.Analyze) })
        {
            var run = Stopwatch.StartNew();
            var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(mode, JobPriority.User), Ct)).Job;
            var done = await scheduler.WaitAsync(job.Id, TimeSpan.FromHours(2));
            run.Stop();
            Assert.Equal(JobState.Completed, done.State);
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | {name} | {run.Elapsed.TotalMilliseconds:0} | | | | {count / run.Elapsed.TotalSeconds:N0} files/s; {done.ResultJson} |"));
        }

        var counts = await lib.Get<IMediaCatalog>().CountAsync(Ct);
        Bench.Line($"| {label} | peak working set (process) | | | | | before {before} MiB, after {Bench.PeakWorkingSetMiB()} MiB; recorded {counts.Recorded:N0}, fingerprinted {counts.Fingerprinted:N0} |");
        Assert.Equal(count, counts.Recorded);
        if (decoding == MediaDecoding.Worker)
        {
            var s = lib.Get<ArchiveX.Preview.Isolation.MediaWorkerPool>().Statistics;
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | decoder workers | | | | | started {s.Started}, requests {s.Requests:N0}, crashed {s.Crashed}, timed out {s.TimedOut}, peak worker commit {s.PeakWorkerMemoryBytes / 1048576} MiB; {s.Restrictions} |"));
        }


        // Cancellation latency: request → job settled, during a forced full re-analysis.
        var latencies = new List<double>();
        for (var r = 0; r < 3; r++)
        {
            var job = (await scheduler.EnqueueAsync(MediaAnalysisService.Request(MediaAnalysisMode.Reanalyze, JobPriority.User), Ct)).Job;
            await Task.Delay(1500, Ct);
            var cancel = Stopwatch.StartNew();
            await scheduler.CancelAsync(job.Id, Ct);
            await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));
            latencies.Add(cancel.Elapsed.TotalMilliseconds);
        }

        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {label} | cancellation (request → job settled), 3 runs | {Bench.Percentile(latencies, 0.5):0} | | {latencies.Max():0} | | one page of files at most |"));
    }

    [Fact]
    public async Task Media_search_similarity_and_grouping_on_synthetic_catalogs()
    {
        Bench.SkipUnlessEnabled();
        Bench.Header($"Phase 13 media search, similarity and grouping — synthetic MediaInfo rows ({DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC, {Environment.ProcessorCount} logical CPUs)");
        foreach (var items in Bench.Sizes())
        {
            var label = Bench.Size(items);
            Bench.CurrentItems = items;
            var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
            using var _1 = dir;
            var open = Stopwatch.StartNew();
            using var lib = await TestLibrary.CreateAsync(dir);
            Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | open + upgrade to schema {lib.Database.SchemaVersion} (incl. pre-migration backup) | {open.Elapsed.TotalMilliseconds:0} | | | | |"));

            var fill = Stopwatch.StartNew();
            var rows = Fill(lib);
            fill.Stop();
            Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | insert {rows:N0} synthetic MediaInfo rows (one transaction, all indexes) | {fill.Elapsed.TotalMilliseconds:0} | | | | {fill.Elapsed.TotalMilliseconds * 1000 / rows:0.0} µs per row |"));

            var reps = items >= 500_000 ? 5 : 11;
            foreach (var (name, text) in new[]
            {
                ("width>=6000 (rare)", "width>=6000"),
                ("orientation:portrait (common)", "orientation:portrait"),
                ("taken:2024-05 (one month)", "taken:2024-05"),
                ("camera:\"cam 7\" (text)", "camera:\"cam 7\""),
                ("duration:1m..2m", "duration:1m..2m"),
                ("type:image width>=3000 -similar:yes", "type:image width>=3000 -similar:yes"),
                ("media:pending", "media:pending"),
            })
            {
                var q = new ItemQuery { Where = SearchSyntax.Parse(text).Expression };
                await Bench.MeasureAsync(label, $"media filter {name}: first page", reps, async () => (await lib.Catalog.QueryItemsAsync(q, Ct)).Items.Count.ToString(CultureInfo.InvariantCulture) + " rows");
                await Bench.MeasureAsync(label, $"media filter {name}: count", reps, async () => (await lib.Catalog.CountItemsAsync(q, Ct)).ToString("N0", CultureInfo.InvariantCulture));
            }

            foreach (var (what, category) in new[] { ("20 pictures (all reasons incl. visual + burst)", 1), ("20 videos (no fingerprint: Phase 12 reasons)", 2) })
            {
                var ids = Ids(lib, 20, category);
                await Bench.MeasureAsync(label, "similar files, " + what, 3, async i =>
                {
                    var n = 0;
                    foreach (var id in ids)
                    {
                        n += (await lib.Get<ISimilarItemsService>().FindAsync(id, Ct)).Count;
                    }

                    return n.ToString(CultureInfo.InvariantCulture) + " results";
                });
            }

            var media = lib.Get<IMediaCatalog>();
            var read = Stopwatch.StartNew();
            var inputs = new List<MediaGroupInput>();
            long after = 0;
            while ((await media.ReadGroupInputsAsync(after, 20_000, Ct)) is { Count: > 0 } batch)
            {
                inputs.AddRange(batch);
                after = batch[^1].Row;
            }

            read.Stop();
            var current = await media.ReadGroupsAsync(Ct);
            var compute = Stopwatch.StartNew();
            var changes = MediaGrouping.Compute(inputs, current, Ct);
            compute.Stop();
            var write = Stopwatch.StartNew();
            await media.WriteGroupsAsync(changes, Ct);
            write.Stop();
            Bench.Line(string.Create(CultureInfo.InvariantCulture,
                $"| {label} | regroup: read {inputs.Count:N0} inputs / compute / write {changes.Count:N0} changes | {read.Elapsed.TotalMilliseconds + compute.Elapsed.TotalMilliseconds + write.Elapsed.TotalMilliseconds:0} | | | | read {read.Elapsed.TotalMilliseconds:0} ms, compute {compute.Elapsed.TotalMilliseconds:0} ms, write {write.Elapsed.TotalMilliseconds:0} ms; peak {Bench.PeakWorkingSetMiB()} MiB |"));
            var size = new FileInfo(lib.Paths.DatabaseFile).Length;
            Bench.Line(string.Create(CultureInfo.InvariantCulture, $"| {label} | database file after MediaInfo rows | | | | | {size / 1048576.0:0} MiB |"));
            lib.CloseKeepingFiles();
        }
    }

    /// <summary>One MediaInfo row per item: about 60 % images, 25 % video, 15 % audio; random 64-bit fingerprints, 1 pair in 50 rows is a planted near-copy (2 bits apart).</summary>
    internal static long FillForPlans(TestLibrary lib) => Fill(lib);

    private static long Fill(TestLibrary lib)
    {
        using var c = lib.Connections.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO MediaInfo (item_id, state, stamp, analyzed_utc, category, format, width, height, duration_ms, taken_local, camera_make, camera_model,
                                   camera_key, has_location, dhash, phash, pband0, pband1, pband2, pband3)
            SELECT id, 0, 'm1|bench', 0, cat, 'synthetic',
                   CASE WHEN cat = 3 THEN NULL ELSE 200 + (h % 7000) END,
                   CASE WHEN cat = 3 THEN NULL ELSE 200 + ((h / 7000) % 7000) END,
                   CASE WHEN cat = 1 THEN NULL ELSE 1000 + (h % 600000) END,
                   CASE WHEN cat = 1 THEN 1577836800000 + (h % 157680000000) END,
                   CASE WHEN cat = 1 THEN 'Cam' END, CASE WHEN cat = 1 THEN 'Model ' || (h % 40) END, CASE WHEN cat = 1 THEN 'CAM MODEL ' || (h % 40) END,
                   (h % 10) = 0, p, p, p & 65535, (p >> 16) & 65535, (p >> 32) & 65535, (p >> 48) & 65535
            FROM (SELECT id,
                         CASE WHEN rowid % 20 < 12 THEN 1 WHEN rowid % 20 < 17 THEN 2 ELSE 3 END AS cat,
                         abs(random()) AS h,
                         CASE WHEN rowid % 50 IN (0, 1) THEN ((((rowid / 2) * 2654435761) % 4294967291) << 32 | (((rowid / 2) * 40503 + 12345) % 4294967291)) + (rowid % 50) * 5 ELSE random() END AS p
                  FROM LibraryItems WHERE trashed_utc IS NULL)
            """;
        var n = cmd.ExecuteNonQuery();
        tx.Commit();
        return n;
    }

    private static List<Guid> Ids(TestLibrary lib, int count, int category = 1)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT item_id FROM MediaInfo WHERE category = $c ORDER BY rowid LIMIT $n";
        cmd.Parameters.AddWithValue("$c", category);
        cmd.Parameters.AddWithValue("$n", count);
        using var r = cmd.ExecuteReader();
        var list = new List<Guid>();
        while (r.Read())
        {
            list.Add(Guid.Parse(r.GetString(0)));
        }

        _ = typeof(SqliteConnection);
        return list;
    }

    private static async Task<List<string>> WriteBasesAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var files = new List<string>();
        var rng = new Random(13);
        for (var i = 0; i < 1000; i++)
        {
            var kind = i % 10;
            string path;
            if (kind < 5)
            {
                path = Path.Combine(folder, $"p{i}.jpg");
                await File.WriteAllBytesAsync(path, await EncodeAsync(BitmapEncoder.JpegEncoderId, 640, 480, rng), Ct);
            }
            else if (kind < 8)
            {
                path = Path.Combine(folder, $"p{i}.png");
                await File.WriteAllBytesAsync(path, await EncodeAsync(BitmapEncoder.PngEncoderId, 256, 256, rng), Ct);
            }
            else if (kind == 8)
            {
                path = Path.Combine(folder, $"a{i}.wav");
                await File.WriteAllBytesAsync(path, Wav(44_100, rng), Ct);
            }
            else
            {
                path = Path.Combine(folder, $"a{i}.mp3");
                await File.WriteAllBytesAsync(path, Mp3(i), Ct);
            }

            files.Add(path);
        }

        return files;
    }

    private static async Task<byte[]> EncodeAsync(Guid encoder, int width, int height, Random rng)
    {
        var pixels = new byte[width * height * 4];
        var (a, b, c) = (rng.Next(1, 9), rng.Next(1, 9), rng.Next(256));
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                pixels[o] = (byte)((x * a + c) & 255);
                pixels[o + 1] = (byte)((y * b) & 255);
                pixels[o + 2] = (byte)(((x + y) * (a + b)) & 255);
                pixels[o + 3] = 255;
            }
        }

        using var memory = new InMemoryRandomAccessStream();
        var e = await BitmapEncoder.CreateAsync(encoder, memory);
        e.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await e.FlushAsync();
        var bytes = new byte[memory.Size];
        using var reader = new DataReader(memory.GetInputStreamAt(0));
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private static byte[] Wav(int rate, Random rng)
    {
        var samples = rate; // 1 s mono 16-bit
        var data = new byte[samples * 2];
        rng.NextBytes(data);
        var wav = new byte[44 + data.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), rate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), data.Length);
        data.CopyTo(wav.AsSpan(44));
        return wav;
    }

    private static byte[] Mp3(int seed)
    {
        static byte[] Frame(string id, string text)
        {
            var body = new byte[] { 3 }.Concat(System.Text.Encoding.UTF8.GetBytes(text)).ToArray();
            var size = body.Length;
            return [.. System.Text.Encoding.ASCII.GetBytes(id), (byte)((size >> 21) & 0x7F), (byte)((size >> 14) & 0x7F), (byte)((size >> 7) & 0x7F), (byte)(size & 0x7F), 0, 0, .. body];
        }

        var frames = Frame("TIT2", "Parça " + seed).Concat(Frame("TPE1", "Sanatçı " + (seed % 17))).Concat(Frame("TALB", "Albüm " + (seed % 5))).ToArray();
        var tagSize = frames.Length;
        byte[] header = [.. "ID3"u8.ToArray(), 4, 0, 0, (byte)((tagSize >> 21) & 0x7F), (byte)((tagSize >> 14) & 0x7F), (byte)((tagSize >> 7) & 0x7F), (byte)(tagSize & 0x7F)];
        var mpeg = new byte[417 * 40];
        for (var f = 0; f < 40; f++)
        {
            mpeg[f * 417] = 0xFF;
            mpeg[f * 417 + 1] = 0xFB;
            mpeg[f * 417 + 2] = 0x90;
            mpeg[f * 417 + 3] = 0x64;
        }

        return [.. header, .. frames, .. mpeg];
    }
}
