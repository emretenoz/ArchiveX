using System.Diagnostics;
using System.Text;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 6 measurements on synthetic data. Assertions are loose (order-of-magnitude regressions only). Numbers are written to
/// the file named by ARCHIVEX_PERF_OUT when set; they are the source of the figures in docs/PROGRESS.md.
/// The 1,000,000-item stress run only happens with ARCHIVEX_STRESS=1.
/// </summary>
[Trait("Category", "Performance")]
public class ReliabilityPerformanceMeasurements
{
    private static readonly StringBuilder Report = new();

    private static void Line(string text)
    {
        lock (Report)
        {
            Report.AppendLine(text);
            if (Environment.GetEnvironmentVariable("ARCHIVEX_PERF_OUT") is { Length: > 0 } path)
            {
                File.AppendAllText(path, text + Environment.NewLine);
            }
        }
    }

    /// <summary>Default checkpoint interval (2 s) as in the app; only retries are immediate.</summary>
    private static JobSchedulerOptions ProductionLike() => new() { RetryBaseDelay = TimeSpan.Zero, IdlePollInterval = TimeSpan.FromMilliseconds(50) };

    private static double Median(List<double> values)
    {
        values.Sort();
        return values.Count == 0 ? 0 : values[values.Count / 2];
    }

    [Fact]
    public async Task Verification_throughput_cancellation_and_queue_latency()
    {
        using var lib = await CreateAsync(options: ProductionLike());
        var importer = lib.Get<IManagedImporter>();

        // Many small blobs (per-file overhead) and a few large ones (sequential throughput).
        for (var i = 0; i < 1000; i++)
        {
            var path = HybridFixture.WriteFile(lib.Directory.Combine("small", $"s{i:D4}.bin"), 4096, i + 1);
            await importer.ImportAsync(new ImportRequest(path), null, Ct);
        }

        var watch = Stopwatch.StartNew();
        var small = await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        var smallTime = watch.Elapsed;
        Assert.Equal(JobState.Completed, small.State);
        Line($"Blob verification, 1000 blobs x 4 KiB: {smallTime.TotalMilliseconds:0} ms ({1000 / smallTime.TotalSeconds:0} blobs/s)");

        for (var i = 0; i < 4; i++)
        {
            var big = lib.Directory.Combine("big", $"b{i}.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(big)!);
            using (var f = new FileStream(big, FileMode.CreateNew))
            {
                var chunk = new byte[1024 * 1024];
                new Random(100 + i).NextBytes(chunk);
                for (var m = 0; m < 64; m++)
                {
                    chunk[0] = (byte)m;
                    f.Write(chunk);
                }
            }

            await importer.ImportAsync(new ImportRequest(big), null, Ct);
        }

        watch.Restart();
        var all = await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        var allTime = watch.Elapsed;
        Assert.Equal(JobState.Completed, all.State);
        var bytes = 1000L * 4096 + (4L * 64 * 1024 * 1024);
        Line($"Blob verification, 1004 blobs / {bytes / 1048576.0:0} MiB (4 x 64 MiB + 1000 x 4 KiB): {allTime.TotalMilliseconds:0} ms ({bytes / 1048576.0 / allTime.TotalSeconds:0} MiB/s, OS file cache warm)");

        watch.Restart();
        var incremental = await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: true));
        Line($"Incremental verification (all verified recently, nothing read): {watch.ElapsedMilliseconds} ms");
        Assert.Equal(JobState.Completed, incremental.State);

        // Cancellation latency: cancel a throttled verification while it is reading.
        var scheduler = lib.Get<JobScheduler>();
        var reading = new TaskCompletionSource();
        void OnChanged(object? s, JobChangedEventArgs e)
        {
            if (e.LiveProgress is { BytesDone: > 0 })
            {
                reading.TrySetResult();
            }
        }

        scheduler.JobChanged += OnChanged;
        var job = (await scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false, throttleMiBPerSecond: 8), Ct)).Job;
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        scheduler.JobChanged -= OnChanged;
        watch.Restart();
        await scheduler.CancelAsync(job.Id, Ct);
        var cancelled = await scheduler.WaitAsync(job.Id);
        Line($"Cancellation latency (throttled verification, cancel → recorded Cancelled): {watch.ElapsedMilliseconds} ms");
        Assert.Equal(JobState.Cancelled, cancelled.State);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));

        // Queue latency: enqueue → handler running, for a cheap job (cache maintenance), 30 samples.
        var latencies = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            // Every Running transition is recorded with its time, keyed by job id: on a slow machine the job can start
            // (and raise the event) before EnqueueAsync returns its id, so the event must not be matched against an id
            // that is not known yet (found on the GitHub Actions runner in Phase 7).
            var running = new System.Collections.Concurrent.ConcurrentDictionary<Guid, double>();
            var changed = new SemaphoreSlim(0);
            var w = Stopwatch.StartNew();
            void OnStart(object? s, JobChangedEventArgs e)
            {
                if (e.Job.State == JobState.Running && running.TryAdd(e.Job.Id, w.Elapsed.TotalMilliseconds))
                {
                    changed.Release();
                }
            }

            scheduler.JobChanged += OnStart;
            var id = (await scheduler.EnqueueAsync(JobRequests.CacheMaintenance(JobPriority.User), Ct)).Job.Id;
            var deadline = Stopwatch.StartNew();
            double startedAt;
            while (!running.TryGetValue(id, out startedAt))
            {
                Assert.True(deadline.Elapsed < TimeSpan.FromSeconds(10), "The cheap job did not start within 10 s.");
                await changed.WaitAsync(TimeSpan.FromMilliseconds(250), Ct);
            }

            latencies.Add(startedAt);
            scheduler.JobChanged -= OnStart;
            await scheduler.WaitAsync(id);
            changed.Dispose();
        }

        Line($"Queue latency (enqueue → running), 30 cheap jobs: median {Median(latencies):0.0} ms, max {latencies.Max():0.0} ms");
    }

    [Fact]
    public async Task Duplicate_analysis_throughput()
    {
        using var lib = await CreateAsync(options: ProductionLike());
        var root = lib.Directory.Combine("dups");
        for (var i = 0; i < 2000; i++)
        {
            // 1000 pairs of identical 32 KiB files.
            HybridFixture.WriteFile(Path.Combine(root, $"d{i / 100:D2}", $"f{i:D4}.bin"), 32 * 1024, (i / 2) + 1);
        }

        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var watch = Stopwatch.StartNew();
        await lib.RunAsync(JobRequests.Scan(source.Id, "dups"));
        Line($"Folder scan of 2000 files (job): {watch.ElapsedMilliseconds} ms");

        watch.Restart();
        var job = await lib.RunAsync(JobRequests.AnalyzeDuplicates());
        var time = watch.Elapsed;
        var summary = await lib.Get<IDuplicateCatalog>().GetSummaryAsync(Ct);
        Assert.Equal(1000, summary.Groups);
        Line($"Duplicate analysis, 2000 files x 32 KiB (all size-matched): {time.TotalMilliseconds:0} ms ({2000 / time.TotalSeconds:0} files/s, {62.5 / time.TotalSeconds:0} MiB/s), {summary.Groups} groups");

        watch.Restart();
        var groups = await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct);
        Line($"First page of 50 duplicate groups: {watch.ElapsedMilliseconds} ms");
        Assert.Equal(50, groups.Count);
        Assert.Equal(JobState.Completed, job.State);
    }

    [Fact]
    public async Task Database_checks_and_restart_recovery_at_100k_items()
    {
        await MeasureCatalogAsync(100_000);
    }

    [Fact]
    public async Task Stress_database_checks_at_1M_items()
    {
        if (Environment.GetEnvironmentVariable("ARCHIVEX_STRESS") != "1")
        {
            Assert.Skip("Set ARCHIVEX_STRESS=1 to run the 1,000,000-item stress measurement (several minutes, ~1 GB temp disk).");
        }

        await MeasureCatalogAsync(1_000_000);
    }

    private static async Task MeasureCatalogAsync(int items)
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        try
        {
            var watch = Stopwatch.StartNew();
            Seed(lib, items);
            Line($"[{items:N0} items] seeding (raw SQL, one transaction): {watch.Elapsed.TotalSeconds:0.0} s, database {new FileInfo(lib.Paths.DatabaseFile).Length / 1048576.0:0} MiB");

            var health = lib.Get<IDatabaseHealth>();
            watch.Restart();
            var quick = await health.CheckAsync(DatabaseCheckLevel.Quick, null, Ct);
            Line($"[{items:N0} items] quick check: {watch.ElapsedMilliseconds} ms ({quick.Status})");
            watch.Restart();
            var full = await health.CheckAsync(DatabaseCheckLevel.Full, null, Ct);
            Line($"[{items:N0} items] full check (integrity_check + FTS + orphans): {watch.ElapsedMilliseconds} ms ({full.Status}, {full.Findings.Count} finding(s))");
            Assert.NotEqual(Domain.Integrity.HealthStatus.Error, full.Status);

            watch.Restart();
            var candidates = await lib.Get<IDuplicateCatalog>().CountHashCandidatesAsync(Ct);
            Line($"[{items:N0} items] duplicate candidate count (size filter): {watch.ElapsedMilliseconds} ms ({candidates.Count:N0} candidates)");
            watch.Restart();
            var page = await lib.Get<IDuplicateCatalog>().GetHashCandidatesAsync(null, 200, Ct);
            Line($"[{items:N0} items] first page of 200 hash candidates: {watch.ElapsedMilliseconds} ms");
            Assert.NotEmpty(page);

            watch.Restart();
            var backup = await health.CreateVerifiedBackupAsync("perf", Ct);
            Line($"[{items:N0} items] verified backup (online backup + integrity_check of the copy): {watch.Elapsed.TotalSeconds:0.0} s, restorable {backup.IsRestorable}");

            // Restart recovery: 5,000 finished jobs + 20 left Running by a "crash".
            var store = lib.Get<IJobStore>();
            for (var i = 0; i < 20; i++)
            {
                var j = (await store.EnqueueAsync(new NewJobRecord(new JobRequest(JobKind.BlobVerification, JobPriority.Maintenance) { DedupKey = "k" + i }, JobResourceClass.Disk, 3), Ct)).Job;
                await store.TryClaimAsync(j.Id, lib.Clock.UtcNow, Ct);
            }

            SeedFinishedJobs(lib, 5000);
            lib.CloseKeepingFiles();
            lib = await CreateAsync(dir, start: false);
            watch.Restart();
            await lib.Get<JobScheduler>().StartAsync(Ct);
            Line($"[{items:N0} items] scheduler start with 20 interrupted + 5,000 finished jobs (reconcile, resume, prune): {watch.ElapsedMilliseconds} ms");
            await lib.Get<JobScheduler>().StopAsync(Ct);
        }
        finally
        {
            lib.Dispose();
        }
    }

    private static void Seed(TestLibrary lib, int items)
    {
        using var c = lib.Connections.Open();
        using var tx = c.BeginTransaction();
        using var item = c.CreateCommand();
        item.Transaction = tx;
        item.CommandText = """
            INSERT INTO LibraryItems (id, display_name, sort_name, extension, size_bytes, storage_presence, availability, added_utc, modified_utc)
            VALUES ($id, $name, $name, '.bin', $size, 2, 1, 0, 0)
            """;
        var pId = item.Parameters.Add("$id", SqliteType.Text);
        var pName = item.Parameters.Add("$name", SqliteType.Text);
        var pSize = item.Parameters.Add("$size", SqliteType.Integer);
        using var loc = c.CreateCommand();
        loc.Transaction = tx;
        loc.CommandText = """
            INSERT INTO FileLocations (id, item_id, kind, path, path_key, dir_key, availability, size_bytes, last_write_utc, added_utc)
            VALUES ($lid, $id, 2, $path, $key, $dir, 1, $size, 0, 0)
            """;
        var lId = loc.Parameters.Add("$lid", SqliteType.Text);
        var lItem = loc.Parameters.Add("$id", SqliteType.Text);
        var lPath = loc.Parameters.Add("$path", SqliteType.Text);
        var lKey = loc.Parameters.Add("$key", SqliteType.Text);
        var lDir = loc.Parameters.Add("$dir", SqliteType.Text);
        var lSize = loc.Parameters.Add("$size", SqliteType.Integer);
        using var doc = c.CreateCommand();
        doc.Transaction = tx;
        doc.CommandText = "INSERT INTO IndexDocuments (doc_id, item_id, indexed_utc) VALUES ($doc, $id, 0); INSERT INTO ItemSearch (rowid, name) VALUES ($doc, $name)";
        var dDoc = doc.Parameters.Add("$doc", SqliteType.Integer);
        var dId = doc.Parameters.Add("$id", SqliteType.Text);
        var dName = doc.Parameters.Add("$name", SqliteType.Text);
        for (var i = 0; i < items; i++)
        {
            var id = Guid.CreateVersion7().ToString("D");
            var name = $"file-{i:D7}.bin";
            var size = 1000 + (i % 50_000); // many shared sizes → realistic candidate counts
            pId.Value = id;
            pName.Value = name;
            pSize.Value = size;
            item.ExecuteNonQuery();
            lId.Value = Guid.CreateVersion7().ToString("D");
            lItem.Value = id;
            lPath.Value = $@"D:\Archive\{i / 1000:D4}\{name}";
            lKey.Value = $@"d:\archive\{i / 1000:D4}\{name}";
            lDir.Value = $@"d:\archive\{i / 1000:D4}";
            lSize.Value = size;
            loc.ExecuteNonQuery();
            dDoc.Value = i + 1;
            dId.Value = id;
            dName.Value = name;
            doc.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static void SeedFinishedJobs(TestLibrary lib, int count)
    {
        using var c = lib.Connections.Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO BackgroundJobs (id, job_type, state, created_utc, finished_utc, updated_utc) VALUES ($id, 'CacheMaintenance', 3, 0, $f, $f)";
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var f = cmd.Parameters.Add("$f", SqliteType.Integer);
        for (var i = 0; i < count; i++)
        {
            id.Value = Guid.CreateVersion7().ToString("D");
            f.Value = TestLibrary.Start.ToUnixTimeMilliseconds() - (i * 60_000L);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();

    }
}
