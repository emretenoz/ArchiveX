using System.Diagnostics;
using System.Globalization;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Integration.Tests.Reliability;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Vault;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Integration.Tests.Performance;

/// <summary>
/// Phase 10 endurance and stress validation. Opt-in: ARCHIVEX_STRESS=1 (ARCHIVEX_RECOVERY_CYCLES scales the repetitions,
/// default 25). Synthetic data in isolated temporary libraries only; bounded sizes; every test records its runtime, peak
/// working set and the checks it made (ARCHIVEX_PERF_OUT) and ends with integrity and foreign-key checks.
/// </summary>
[Trait("Category", "Stress")]
public class RecoveryEnduranceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Cycles => Environment.GetEnvironmentVariable("ARCHIVEX_RECOVERY_CYCLES") is { Length: > 0 } s ? int.Parse(s, CultureInfo.InvariantCulture) : 25;

    private static void SkipUnlessStress()
    {
        if (!Bench.Stress)
        {
            Assert.Skip("Endurance test: set ARCHIVEX_STRESS=1 (optionally ARCHIVEX_RECOVERY_CYCLES). See docs/BACKUP_RECOVERY.md.");
        }
    }

    private static void Report(string test, string dataset, TimeSpan runtime, string measured, string checks) =>
        Bench.Line(string.Create(CultureInfo.InvariantCulture,
            $"| {test} | {dataset} | {runtime.TotalSeconds:0.0} s | {Bench.PeakWorkingSetMiB()} MiB | {measured} | {checks} |"));

    [Fact]
    public async Task Repeated_backup_validate_restore_cycles_converge_to_the_backed_up_catalog()
    {
        SkipUnlessStress();
        using var dir = new TestDirectory();
        var watch = Stopwatch.StartNew();
        var backupTimes = new List<double>();
        var lib = await ReliabilityFixture.CreateAsync(dir, start: false);
        await BackupRestoreTests.SeedAsync(lib, referenced: 2000, imported: 5);
        for (var cycle = 0; cycle < Cycles; cycle++)
        {
            for (var i = 0; i < 50; i++)
            {
                await lib.AddReferencedAsync($"c{cycle}-{i}.txt");
            }

            var health = lib.Get<IDatabaseHealth>();
            var t = Stopwatch.StartNew();
            var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
            backupTimes.Add(t.Elapsed.TotalMilliseconds);
            var expected = BackupRestoreTests.Fingerprint(lib.Paths.DatabaseFile);
            await lib.AddReferencedAsync($"lost-{cycle}.txt"); // after the backup: must not survive the restore
            await health.ScheduleRestoreAsync(await health.ValidateBackupAsync(backup.Path, Ct), Ct);
            var paths = lib.Paths;
            lib.CloseKeepingFiles();
            var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(cycle + 1), NullLogger.Instance)!;
            Assert.True(outcome.Succeeded, outcome.Message);
            Assert.Equal(expected, BackupRestoreTests.Fingerprint(paths.DatabaseFile));
            lib = await ReliabilityFixture.CreateAsync(dir, start: false);
        }

        Assert.Equal((true, 0L), BackupRestoreTests.Health(lib.Paths.DatabaseFile));
        var backups = lib.Get<IDatabaseHealth>().ListBackups();
        lib.CloseKeepingFiles();
        Report("Backup → validate → restore cycles", $"{Cycles} cycles, 2,005+ items", watch.Elapsed,
            $"backup median {Bench.Percentile(backupTimes, 50):0} ms, p95 {Bench.Percentile(backupTimes, 95):0} ms; {backups.Count} backups kept",
            "every restore = backed-up fingerprint; integrity + FK clean");
    }

    [Fact]
    public async Task Hundreds_of_interrupted_imports_converge_without_duplicates_or_leftovers()
    {
        SkipUnlessStress();
        using var dir = new TestDirectory();
        var watch = Stopwatch.StartNew();
        var random = new Random(2026);
        var files = Enumerable.Range(0, 40).Select(i => HybridFixture.WriteFile(dir.Combine("originals", $"f{i}.bin"), 20_000 + i * 131, 500 + i)).ToArray();
        var original = HybridFixture.Snapshot(dir.Combine("originals"));
        var imported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var iterations = Cycles * 8;
        for (var n = 0; n < iterations; n++)
        {
            var mode = random.Next(4);
            var hooks = mode switch
            {
                0 => new ImporterHooks { AfterFinalize = _ => throw new BackupRestoreTests.SimulatedKill() },
                1 => new ImporterHooks { CreateStaging = (p, s) => throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)) },
                _ => new ImporterHooks(),
            };
            var lib = await ReliabilityFixture.CreateAsync(dir, start: false, configure: s => s.Replace(ServiceDescriptor.Singleton(sp => new ManagedImporter(
                sp.GetRequiredService<IManagedStorageLocation>(), sp.GetRequiredService<IImportJournal>(), sp.GetRequiredService<IContentHasher>(),
                sp.GetRequiredService<IClock>(), NullLogger<ManagedImporter>.Instance, hooks, sp.GetRequiredService<BlobGate>()))));
            await lib.Get<IImportRecovery>().RecoverAsync(Ct);
            var file = files[random.Next(files.Length)];
            using var cts = new CancellationTokenSource();
            if (mode == 2)
            {
                cts.CancelAfter(random.Next(0, 3)); // cancellation at a random early point
            }

            try
            {
                await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(file), null, cts.Token);
                imported.Add(file);
            }
            catch (Exception ex) when (ex is BackupRestoreTests.SimulatedKill or ImportException or OperationCanceledException)
            {
            }

            lib.CloseKeepingFiles();
        }

        using var final = await ReliabilityFixture.CreateAsync(dir, start: false);
        await final.Get<IImportRecovery>().RecoverAsync(Ct);
        var second = await final.Get<IImportRecovery>().RecoverAsync(Ct);
        await final.Get<JobScheduler>().StartAsync(Ct); // same order as the app: import recovery, then jobs
        var vault = await final.VaultAsync();
        Assert.Equal((0, 0), (second.InterruptedJobs, second.StagingFilesRemoved));
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        Assert.Equal(original, HybridFixture.Snapshot(dir.Combine("originals")));
        Assert.Equal((true, 0L), BackupRestoreTests.Health(final.Paths.DatabaseFile));
        var blobs = await final.Get<IIntegrityStore>().CountBlobsAsync(Ct);
        Assert.True(blobs <= files.Length);
        await final.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        Assert.Equal(0, (await final.Get<IIntegrityStore>().GetBlobCountsAsync(Ct)).Problems);
        Report("Interrupted imports (kill after finalize / disk full / cancel / ok)", $"{iterations} imports of 40 files", watch.Elapsed,
            $"{imported.Count} distinct files imported, {blobs} blobs", "no staging leftovers; recovery idempotent; vault verified; originals unchanged");
    }

    [Fact]
    public async Task Repeated_real_process_kills_and_restarts_never_lose_a_committed_transaction()
    {
        SkipUnlessStress();
        using var dir = new TestDirectory();
        var watch = Stopwatch.StartNew();
        var random = new Random(7);
        var root = dir.Combine("appdata");
        var previous = 0L;
        for (var cycle = 0; cycle < Cycles; cycle++)
        {
            var target = previous + 5 + random.Next(30);
            var lines = await ProcessKillTests.RunAndKillAsync(root, string.Empty, l => l.StartsWith("COMMITTED ", StringComparison.Ordinal) && long.Parse(l[10..], CultureInfo.InvariantCulture) >= target, "commit-loop");
            var announced = lines.Where(l => l.StartsWith("COMMITTED ", StringComparison.Ordinal)).Select(l => long.Parse(l[10..], CultureInfo.InvariantCulture)).Max();
            var lib = await TestLibrary.OpenAsync(dir); // not disposed: that would delete the test directory
            Assert.Equal(DatabaseState.Ready, lib.Database.State);
            var count = await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct);
            Assert.InRange(count, announced, announced + 1);
            Assert.True(count >= previous);
            previous = count;
            lib.CloseKeepingFiles();
        }

        Assert.Equal((true, 0L), BackupRestoreTests.Health(Path.Combine(root, "library", "archivex.db")));
        Report("Real process kills during commits", $"{Cycles} kills", watch.Elapsed, $"{previous} items committed in total", "no announced commit lost; integrity + FK clean after each restart");
    }

    [Fact]
    public async Task Backups_while_indexing_and_repeated_backup_cancellation_leave_only_complete_backups()
    {
        SkipUnlessStress();
        using var dir = new TestDirectory();
        var watch = Stopwatch.StartNew();
        using var lib = await ReliabilityFixture.CreateAsync(dir);
        var root = dir.Combine("Referans");
        var fileCount = SyntheticCatalog.WriteFileTree(root, 5000);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var scan = (await lib.Get<JobScheduler>().EnqueueAsync(JobRequests.Scan(source.Id, "ref"), Ct)).Job;
        var health = (DatabaseHealthService)lib.Get<IDatabaseHealth>();
        var completed = 0;
        while ((await lib.Get<IJobStore>().GetAsync(scan.Id, Ct))!.State is JobState.Pending or JobState.Running)
        {
            var b = await health.CreateVerifiedBackupAsync("manual", null, Ct); // concurrent with the scan's batch commits
            Assert.True(b.IsRestorable, string.Join("; ", b.Problems));
            completed++;
        }

        Assert.Equal(JobState.Completed, (await lib.Get<JobScheduler>().WaitAsync(scan.Id, TimeSpan.FromMinutes(5))).State);
        Assert.Equal(fileCount, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));

        var random = new Random(3);
        var cancelled = 0;
        for (var i = 0; i < Cycles * 2; i++)
        {
            using var cts = new CancellationTokenSource();
            var stopAt = random.Next(1, 40);
            health.BackupHooks = new BackupHooks { PagesPerStep = 4, AfterStep = pages => { if (pages >= stopAt * 4) { cts.Cancel(); } } };
            try
            {
                await health.CreateVerifiedBackupAsync("manual", null, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }
        }

        health.BackupHooks = null;
        Assert.Empty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory, "*.partial*"));
        Assert.All(health.ListBackups(), b => Assert.Equal(BackupRecordStatus.Verified, b.Status));
        var last = await health.CreateVerifiedBackupAsync("manual", null, Ct);
        Assert.Equal(fileCount, last.Items);
        Report("Backups during a 5,000-file scan + repeated cancellation", $"{fileCount:N0} files", watch.Elapsed,
            $"{completed} backups during the scan, {cancelled} cancelled", "all listed backups verified; no partial files; final backup has every item");
    }

    [Fact]
    public async Task Start_up_probe_cost_after_a_clean_and_after_an_unexpected_end()
    {
        SkipUnlessStress();
        var items = Environment.GetEnvironmentVariable("ARCHIVEX_STRESS_SIZE") is { Length: > 0 } s ? int.Parse(s, CultureInfo.InvariantCulture) : 100_000;
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _d = dir;
        var path = Path.Combine(dir.Combine("appdata"), "library", "archivex.db");
        var cheap = new List<double>();
        var deep = new List<double>();
        var init = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            var t = Stopwatch.StartNew();
            Assert.True(DatabaseProbe.Probe(path, null, Ct).IsHealthy);
            cheap.Add(t.Elapsed.TotalMilliseconds);
            t.Restart();
            Assert.True(DatabaseProbe.Probe(path, DatabaseCheckLevel.Quick, Ct).IsHealthy);
            deep.Add(t.Elapsed.TotalMilliseconds);
            t.Restart();
            var lib = await TestLibrary.OpenAsync(dir); // full initialization (probe + migration runner), unclean previous session
            init.Add(t.Elapsed.TotalMilliseconds);
            Assert.Equal(DatabaseState.Ready, lib.Database.State);
            lib.Database.MarkSessionClosed();
            lib.CloseKeepingFiles();
        }

        Report("Start-up probe", SyntheticCatalog.Describe(items), TimeSpan.FromMilliseconds(cheap.Sum() + deep.Sum() + init.Sum()),
            $"cheap probe median {Bench.Percentile(cheap, 50):0.0} ms; deep (quick_check) median {Bench.Percentile(deep, 50):0} ms; initialization median {Bench.Percentile(init, 50):0} ms",
            "deep check runs only after an unexpected end or recorded damage");
    }

    [Fact]
    public async Task Large_catalog_backup_and_checks_stay_bounded()
    {
        SkipUnlessStress();
        var items = Environment.GetEnvironmentVariable("ARCHIVEX_STRESS_SIZE") is { Length: > 0 } s ? int.Parse(s, CultureInfo.InvariantCulture) : 100_000;
        var (dir, _) = await SyntheticCatalog.PrepareAsync(items);
        using var _d = dir;
        using var lib = await TestLibrary.CreateAsync(dir, s => s.AddArchiveXStorageForTests());
        var health = lib.Get<IDatabaseHealth>();
        GC.Collect();
        var heapBefore = Bench.ManagedHeapMiB();
        var watch = Stopwatch.StartNew();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        var backupTime = watch.Elapsed;
        var heapAfter = Bench.ManagedHeapMiB();
        Assert.True(backup.IsRestorable);
        Assert.Equal(items, backup.Items);

        watch.Restart();
        var preview = await health.PreviewRestoreAsync(backup.Path, Ct);
        var previewTime = watch.Elapsed;
        var checks = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            var t = Stopwatch.StartNew();
            var quick = await health.CheckAsync(DatabaseCheckLevel.Quick, null, Ct);
            Assert.NotEqual(Domain.Integrity.HealthStatus.Error, quick.Status);
            checks.Add(t.Elapsed.TotalMilliseconds);
        }

        watch.Restart();
        var storage = await health.CheckCatalogAgainstStorageAsync(Ct);
        var storageTime = watch.Elapsed;
        Assert.True(preview.CanRestore);
        Assert.Equal(items, storage.Items);
        Assert.True(heapAfter - heapBefore < 64, $"managed heap grew {heapAfter - heapBefore} MiB during the backup (streamed, not buffered)");
        Report("Large catalog backup + checks", SyntheticCatalog.Describe(items), backupTime + previewTime + storageTime,
            $"backup+validate {backupTime.TotalSeconds:0.0} s ({new FileInfo(backup.Path).Length / (1024 * 1024)} MiB), preview {previewTime.TotalSeconds:0.0} s, quick check median {Bench.Percentile(checks, 50):0} ms, storage check {storageTime.TotalSeconds:0.0} s",
            $"heap growth {heapAfter - heapBefore} MiB; counts match");
    }
}
