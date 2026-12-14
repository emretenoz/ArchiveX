using System.Globalization;
using ArchiveX.Application;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Storage;
using ArchiveX.Indexing;
using ArchiveX.Infrastructure;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Storage;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Vault;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.CrashHelper;

/// <summary>
/// Usage: <c>ArchiveX.CrashHelper &lt;scenario&gt; &lt;data root&gt; [argument]</c>. Prints progress lines on stdout and then
/// blocks (or keeps working) until the test kills the process. Scenarios: commit-loop, backup, restore &lt;step&gt;,
/// import &lt;file&gt;, finalize &lt;file&gt;.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: ArchiveX.CrashHelper <scenario> <data root> [argument]");
            return 2;
        }

        // Safety: synthetic test folders only, never a real profile.
        var root = Path.GetFullPath(args[1]);
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ArchiveX.Tests"));
        if (!root.StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("refusing to run outside " + testRoot);
            return 3;
        }

        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        switch (args[0])
        {
            case "commit-loop":
                await CommitLoopAsync(paths);
                return 0;
            case "backup":
                await BackupAsync(paths);
                return 0;
            case "restore":
                await RestoreAsync(paths, args[2]);
                return 0;
            case "import":
                await ImportAsync(paths, args[2], blockAfterFinalize: false);
                return 0;
            case "finalize":
                await ImportAsync(paths, args[2], blockAfterFinalize: true);
                return 0;
            case "scan":
                await ScanAsync(paths, args[2]);
                return 0;
            case "automation":
                await AutomationAsync(paths, args[2]);
                return 0;
            case "fileop":
                await FileOperationAsync(paths, args[2], args[3]);
                return 0;
            case "renameop":
                await RenameOperationAsync(paths, args[2], args[3], args[4]);
                return 0;
            case "fileops-walk":
                await FileOpsWalkAsync(paths, args[2], args[3]);
                return 0;
            case "seed-walk":
                await SeedWalkAsync(paths, args[2]);
                return 0;
            default:
                Console.Error.WriteLine("unknown scenario " + args[0]);
                return 2;
        }
    }

    private static async Task<ServiceProvider> OpenAsync(AppPaths paths, ImporterHooks? hooks = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage();
        if (hooks is not null)
        {
            services.Replace(ServiceDescriptor.Singleton(sp => new ManagedImporter(
                sp.GetRequiredService<IManagedStorageLocation>(), sp.GetRequiredService<IImportJournal>(), sp.GetRequiredService<IContentHasher>(),
                sp.GetRequiredService<IClock>(), NullLogger<ManagedImporter>.Instance, hooks, sp.GetRequiredService<BlobGate>())));
        }

        var provider = services.BuildServiceProvider();
        var database = provider.GetRequiredService<ILibraryDatabase>();
        await database.InitializeAsync();
        if (database.State != DatabaseState.Ready)
        {
            throw new InvalidOperationException("library not ready: " + database.FailureReason);
        }

        return provider;
    }

    /// <summary>
    /// Phase 15: registers <paramref name="folder"/> and runs its scan as a durable job (the real scheduler and handler). After the
    /// job saved its first checkpoint it announces CHECKPOINTED, then announces every listed folder (DIR n) so the test can kill the
    /// process in the middle of the walk.
    /// </summary>
    private static async Task ScanAsync(AppPaths paths, string folder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage();
        ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(services);
        var provider = services.BuildServiceProvider();
        var database = provider.GetRequiredService<ILibraryDatabase>();
        await database.InitializeAsync();
        var source = await provider.GetRequiredService<ArchiveX.Application.Sources.ISourceService>().RegisterAsync(folder);
        var scheduler = provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
        var jobs = provider.GetRequiredService<ArchiveX.Application.Jobs.IJobStore>();
        var scanner = (ArchiveX.Indexing.Scanning.FolderScanner)provider.GetRequiredService<ArchiveX.Application.Sources.IFolderScanner>();
        Guid? jobId = null;
        var listed = 0;
        var announced = false;
        scanner.AfterDirectory = _ =>
        {
            Thread.Sleep(15); // a slow disk: the walk takes several checkpoint intervals
            listed++;
            if (!announced && jobId is { } id && jobs.GetAsync(id).GetAwaiter().GetResult()?.CheckpointJson is not null)
            {
                announced = true;
                Say("CHECKPOINTED");
            }

            if (announced)
            {
                Say("DIR " + listed.ToString(CultureInfo.InvariantCulture));
            }
        };
        await scheduler.StartAsync();
        jobId = (await scheduler.EnqueueAsync(ArchiveX.Application.Jobs.JobRequests.Scan(source.Id, "crash"))).Job.Id;
        Say("JOB " + jobId.Value.ToString("D"));
        await scheduler.WaitForSettledAsync(jobId.Value);
        Say("SCAN-DONE");
    }

    /// <summary>
    /// Phase 14: seeds 3,000 items, a tag and a rule, and runs the rule as a durable job (the real scheduler, handler and store).
    /// It announces each committed batch (BATCH n) and blocks, alive, at the requested commit point so the test kills the process
    /// there: <c>batch</c> after the 3rd committed batch, <c>before-commit</c> after planning the 2nd batch, <c>final</c> after the
    /// last batch (before the run is marked complete), <c>revert</c> after the 2nd committed batch of the run's undo.
    /// </summary>
    private static async Task AutomationAsync(AppPaths paths, string stage)
    {
        var provider = await OpenAsync(paths);
        var catalog = provider.GetRequiredService<ILibraryCatalog>();
        for (var i = 0; i < 3_000; i++)
        {
            await catalog.AddItemAsync(new NewLibraryItem($"auto-{i:D5}.txt", i), new NewReferencedLocation(Path.Combine(paths.Root, "files", $"auto-{i:D5}.txt"), i));
        }

        var tag = await provider.GetRequiredService<ArchiveX.Application.Organization.ITagService>().CreateAsync("Otomatik");
        var service = provider.GetRequiredService<ArchiveX.Application.Automation.AutomationService>();
        var rule = await service.CreateRuleAsync(new ArchiveX.Application.Automation.AutomationRuleDraft("crash",
            ArchiveX.Domain.Search.SearchExpression.Of(new ArchiveX.Domain.Search.SearchTerm(ArchiveX.Domain.Search.SearchField.Extension, ArchiveX.Domain.Search.SearchComparison.Equals) { Text = "txt" }),
            [new ArchiveX.Domain.Automation.AutomationAction(ArchiveX.Domain.Automation.AutomationActionKind.AddTag, tag.Id), new ArchiveX.Domain.Automation.AutomationAction(ArchiveX.Domain.Automation.AutomationActionKind.SetFavorite)]));
        var runHandler = provider.GetRequiredService<ArchiveX.Application.Automation.AutomationRunJobHandler>();
        var revertHandler = provider.GetRequiredService<ArchiveX.Application.Automation.AutomationRevertJobHandler>();
        runHandler.AfterBatchCommitted = (_, n) =>
        {
            Say("BATCH " + n.ToString(CultureInfo.InvariantCulture));
            if (stage == "batch" && n == 3)
            {
                Hang("KILL-ME");
            }

            if (stage == "final" && n == 7)
            {
                Hang("KILL-ME");
            }

            return Task.CompletedTask;
        };
        runHandler.BeforeBatchCommit = (_, n) =>
        {
            if (stage == "before-commit" && n == 1)
            {
                Hang("KILL-ME");
            }

            return Task.CompletedTask;
        };
        revertHandler.AfterBatchCommitted = (_, n) =>
        {
            Say("REVERT " + n.ToString(CultureInfo.InvariantCulture));
            if (n == 2)
            {
                Hang("KILL-ME");
            }

            return Task.CompletedTask;
        };
        var scheduler = provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
        await scheduler.StartAsync();
        var start = await service.RunAsync([rule.Id]);
        Say("RUN " + start.Run!.Id.ToString("D"));
        await scheduler.WaitForSettledAsync(start.Job!.Id);
        Say("RUN-DONE");
        if (stage == "revert")
        {
            var revert = await service.RevertAsync(start.Run.Id);
            await scheduler.WaitForSettledAsync(revert.Job.Id);
        }

        Say("ALL-DONE");
    }

    /// <summary>
    /// Phase 14 real-app walk: registers <paramref name="folder"/> (synthetic files only, under the test root), scans it and creates
    /// the tags and the collection the walk's rules use. Exits when done (the app is started afterwards on the same data folder).
    /// </summary>
    private static async Task SeedWalkAsync(AppPaths paths, string folder)
    {
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ArchiveX.Tests"));
        if (!Path.GetFullPath(folder).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("refusing to register a folder outside " + testRoot);
            return;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage();
        ArchiveX.Indexing.DependencyInjection.AddArchiveXIndexing(services);
        await using var provider = services.BuildServiceProvider();
        var database = provider.GetRequiredService<ILibraryDatabase>();
        await database.InitializeAsync();
        var source = await provider.GetRequiredService<ArchiveX.Application.Sources.ISourceService>().RegisterAsync(folder);
        var scheduler = provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
        await scheduler.StartAsync();
        var job = await scheduler.EnqueueAsync(ArchiveX.Application.Jobs.JobRequests.Scan(source.Id, "walk"));
        await scheduler.WaitForSettledAsync(job.Job.Id);
        var tags = provider.GetRequiredService<ArchiveX.Application.Organization.ITagService>();
        await tags.CreateAsync("Belge", "#0078D4");
        await tags.CreateAsync("Fotoğraf", "#16C60C");
        await provider.GetRequiredService<ArchiveX.Application.Organization.ICollectionService>().CreateAsync("Proje");
        await scheduler.StopAsync();
        database.MarkSessionClosed();
        Say("SEEDED " + source.Id.ToString("D"));
    }

    /// <summary>
    /// Phase 19: registers <paramref name="work"/>\A and \B, writes a 24 MiB synthetic file into A, scans, plans a cross-volume move of
    /// it to B, approves it and runs it as a real job. At <paramref name="point"/> (copying, prepared, committed, source-removed) it
    /// announces KILL-ME and blocks so the test kills the process there. The Recycle Bin is simulated by a folder of the test directory.
    /// </summary>
    private static async Task FileOperationAsync(AppPaths paths, string point, string work)
    {
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ArchiveX.Tests"));
        if (!Path.GetFullPath(work).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("refusing a work folder outside " + testRoot);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage().AddArchiveXIndexing();
        var options = new ArchiveX.Application.FileOperations.FileOperationOptions { ForceCrossVolume = true };
        var fs = new SimulatedRecycleFileSystem(Path.Combine(work, "$simulated-recycle-bin"));
        services.Replace(ServiceDescriptor.Singleton(options));
        services.Replace(ServiceDescriptor.Singleton<ArchiveX.Application.FileOperations.IFileOperationFileSystem>(fs));
        services.Replace(ServiceDescriptor.Singleton(sp => new ArchiveX.Storage.FileOperations.FileOperationExecutor(
            sp.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationStore>(), fs, sp.GetRequiredService<IContentHasher>(), options,
            NullLogger<ArchiveX.Storage.FileOperations.FileOperationExecutor>.Instance, sp.GetRequiredService<ArchiveX.Application.Security.PathProtection>(),
            new ArchiveX.Storage.FileOperations.FileOperationHooks
            {
                At = (_, _, p) =>
                {
                    Say("AT " + p);
                    if (p == point)
                    {
                        Hang("KILL-ME");
                    }
                },
            })));
        var provider = services.BuildServiceProvider();
        var database = provider.GetRequiredService<ILibraryDatabase>();
        await database.InitializeAsync();
        var a = Directory.CreateDirectory(Path.Combine(work, "A")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(work, "B")).FullName;
        var file = Path.Combine(a, "büyük video.mp4");
        var data = new byte[24 * 1024 * 1024];
        new Random(19).NextBytes(data);
        await File.WriteAllBytesAsync(file, data);
        var sources = provider.GetRequiredService<ArchiveX.Application.Sources.ISourceService>();
        var sourceA = await sources.RegisterAsync(a, "A");
        await sources.RegisterAsync(b, "B");
        await provider.GetRequiredService<ArchiveX.Application.Sources.IFolderScanner>().ScanAsync(sourceA.Id, null);
        var item = await provider.GetRequiredService<ILibraryCatalog>().FindByPathAsync(file) ?? throw new InvalidOperationException("not scanned");
        var service = provider.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationService>();
        var scheduler = provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
        await scheduler.StartAsync();
        var plan = await service.PlanAsync(new ArchiveX.Application.FileOperations.FileOperationRequest(ArchiveX.Domain.FileOperations.FileOperationKind.Move,
            [new ArchiveX.Application.FileOperations.OperationTarget(item.Id)]) { Destination = b });
        Say("PLAN " + plan.Id.ToString("D"));
        var job = await service.ApproveAsync(plan.Id);
        await scheduler.WaitForSettledAsync(job);
        Say("ALL-DONE");
    }

    /// <summary>
    /// Phase 19 real-app walk. <c>fileops-walk &lt;data root&gt; &lt;step&gt; &lt;work folder&gt;</c>, synthetic files only, under the test root:
    /// <c>seed</c> registers work\A and work\B, writes synthetic files (Turkish names, a duplicate pair, a 1 GiB file), scans, hashes the
    /// duplicates, sets English, then starts a same-volume move job and announces KILL-ME at its prepared step (the walk kills the
    /// process, so the app finds an interrupted operation); <c>lang-en</c> / <c>lang-tr</c> set the UI language; <c>verify</c> prints the
    /// integrity facts of the library and the work folder after the walk.
    /// </summary>
    private static async Task FileOpsWalkAsync(AppPaths paths, string step, string work)
    {
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ArchiveX.Tests"));
        if (!Path.GetFullPath(work).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("refusing a work folder outside " + testRoot);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage().AddArchiveXIndexing();
        var hang = new ArchiveX.Storage.FileOperations.FileOperationHooks
        {
            At = (_, _, p) =>
            {
                Say("AT " + p);
                if (p == "prepared")
                {
                    Hang("KILL-ME");
                }
            },
        };
        services.Replace(ServiceDescriptor.Singleton(sp => new ArchiveX.Storage.FileOperations.FileOperationExecutor(
            sp.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationStore>(), sp.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationFileSystem>(),
            sp.GetRequiredService<IContentHasher>(), sp.GetRequiredService<ArchiveX.Application.FileOperations.FileOperationOptions>(),
            NullLogger<ArchiveX.Storage.FileOperations.FileOperationExecutor>.Instance, sp.GetRequiredService<ArchiveX.Application.Security.PathProtection>(), hang)));
        await using var provider = services.BuildServiceProvider();
        var database = provider.GetRequiredService<ILibraryDatabase>();
        await database.InitializeAsync();
        var settings = provider.GetRequiredService<ArchiveX.Application.Settings.ISettingsService>();
        switch (step)
        {
            case "lang-en":
            case "lang-tr":
            {
                await settings.UpdateAsync(current => current with { Language = step == "lang-tr" ? ArchiveX.Application.Settings.LanguagePreference.Turkish : ArchiveX.Application.Settings.LanguagePreference.English });
                Say("LANGUAGE " + step);
                return;
            }

            case "verify":
            {
                using var c = provider.GetRequiredService<SqliteConnectionFactory>().Open();
                string Q(string sql)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = sql;
                    using var r = cmd.ExecuteReader();
                    var rows = new List<string>();
                    while (r.Read())
                    {
                        rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture))));
                    }

                    return string.Join("; ", rows);
                }

                Say("INTEGRITY " + Q("PRAGMA integrity_check"));
                Say("FOREIGN-KEYS " + (Q("SELECT count(*) FROM pragma_foreign_key_check")));
                Say("FTS " + Q("INSERT INTO ItemSearch(ItemSearch, rank) VALUES ('integrity-check', 1); SELECT 'ok'"));
                Say("ITEMS " + Q("SELECT count(*), sum(trashed_utc IS NOT NULL) FROM LibraryItems"));
                Say("LOCATIONS " + Q("SELECT kind, availability, count(*) FROM FileLocations GROUP BY kind, availability"));
                Say("UNINDEXED " + Q("SELECT count(*) FROM LibraryItems i WHERE NOT EXISTS (SELECT 1 FROM IndexDocuments d WHERE d.item_id = i.id)"));
                Say("OPERATIONS " + Q("SELECT kind, state, item_count, rollback_requested FROM FileOperations ORDER BY created_utc"));
                Say("ROWS " + Q("SELECT o.kind, i.action, i.step, i.outcome, i.issue, count(*) FROM FileOperationItems i JOIN FileOperations o ON o.id = i.operation_id GROUP BY 1, 2, 3, 4, 5"));
                Say("JOBS " + Q("SELECT job_type, state, count(*) FROM BackgroundJobs WHERE job_type = 'FileOperation' GROUP BY 1, 2"));
                Say("STAGING " + Directory.EnumerateFiles(work, ".axop-*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Count());
                foreach (var file in Directory.EnumerateFiles(work, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Order(StringComparer.Ordinal))
                {
                    var info = new FileInfo(file);
                    var hash = info.Length > 64 * 1024 * 1024 ? "large" : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))[..16];
                    Say("FILE " + Path.GetRelativePath(work, file) + " " + info.Length.ToString(CultureInfo.InvariantCulture) + " " + hash);
                }

                return;
            }
        }

        // seed
        var a = Directory.CreateDirectory(Path.Combine(work, "A")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(work, "B")).FullName;
        Directory.CreateDirectory(Path.Combine(work, "Dışa aktarım"));
        void Write(string name, int size, int seed)
        {
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(Path.Combine(a, name), data);
        }

        Write("rapor 2026.pdf", 20_000, 1);
        Write("çiçek.jpg", 30_000, 2);
        Write("ağaç.png", 40_000, 3);
        Write("uzun ad İstanbul Ğğ Şş.txt", 500, 4);
        File.WriteAllText(Path.Combine(a, "ArchiveX-walk-kopya-1.txt"), "Phase 19 walk: synthetic duplicate content, safe to delete.");
        File.WriteAllText(Path.Combine(a, "ArchiveX-walk-kopya-2.txt"), "Phase 19 walk: synthetic duplicate content, safe to delete.");
        await using (var big = File.Create(Path.Combine(a, "büyük arşiv.bin")))
        {
            var block = new byte[8 * 1024 * 1024];
            new Random(9).NextBytes(block);
            for (var i = 0; i < 128; i++)
            {
                await big.WriteAsync(block);
            }
        }

        await settings.UpdateAsync(current => current with { Language = ArchiveX.Application.Settings.LanguagePreference.English });
        var sources = provider.GetRequiredService<ArchiveX.Application.Sources.ISourceService>();
        var sourceA = await sources.RegisterAsync(a, "A");
        await sources.RegisterAsync(b, "B");
        await provider.GetRequiredService<ArchiveX.Application.Sources.IFolderScanner>().ScanAsync(sourceA.Id, null);
        var scheduler = provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
        await scheduler.StartAsync();
        var analysis = await scheduler.EnqueueAsync(ArchiveX.Application.Jobs.JobRequests.AnalyzeDuplicates());
        await scheduler.WaitForSettledAsync(analysis.Job.Id);
        Say("SEEDED");
        var item = await provider.GetRequiredService<ILibraryCatalog>().FindByPathAsync(Path.Combine(a, "ağaç.png")) ?? throw new InvalidOperationException("not scanned");
        var service = provider.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationService>();
        var plan = await service.PlanAsync(new ArchiveX.Application.FileOperations.FileOperationRequest(ArchiveX.Domain.FileOperations.FileOperationKind.Move,
            [new ArchiveX.Application.FileOperations.OperationTarget(item.Id)]) { Destination = b });
        Say("PLAN " + plan.Id.ToString("D") + " " + plan.Items[0].Action);
        var job = await service.ApproveAsync(plan.Id);
        await scheduler.WaitForSettledAsync(job);
        Say("NOT-KILLED");
    }

    /// <summary>The real Windows primitives, except that "recycling" moves the file into a folder of the test directory.</summary>
    private sealed class SimulatedRecycleFileSystem(string bin) : ArchiveX.Application.FileOperations.IFileOperationFileSystem
    {
        private readonly ArchiveX.Storage.FileOperations.WindowsFileOperationFileSystem _inner = new();

        public ArchiveX.Application.FileOperations.FileFacts Probe(string path) => _inner.Probe(path);

        public ArchiveX.Application.FileOperations.VolumeFacts? GetVolume(string path) => _inner.GetVolume(path);

        public bool CanRecycle(string path) => true;

        public Stream OpenSource(string path) => _inner.OpenSource(path);

        public Stream CreateStaging(string path, long size) => _inner.CreateStaging(path, size);

        public void MoveNoReplace(string source, string destination, string? expectedFileId) => _inner.MoveNoReplace(source, destination, expectedFileId);

        public ArchiveX.Application.FileOperations.RecycleResult Recycle(string path)
        {
            Directory.CreateDirectory(bin);
            File.Move(path, Path.Combine(bin, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path)));
            return ArchiveX.Application.FileOperations.RecycleResult.Recycled;
        }

        public bool DeleteOwnFile(string path, string? expectedFileId) => _inner.DeleteOwnFile(path, expectedFileId);
    }

    /// <summary>
    /// Phase 20: <c>renameop &lt;data root&gt; &lt;point&gt; &lt;work folder&gt; &lt;rename|undo&gt;</c>. Registers work\A with three synthetic files,
    /// then runs a bulk rename as a real job; for <c>undo</c> the rename finishes first and the undo job is the one that hangs. The job
    /// announces KILL-ME at the given durable point (<c>prepared</c> or <c>source-removed</c>) of its last row and waits to be killed.
    /// </summary>
    private static async Task RenameOperationAsync(AppPaths paths, string point, string work, string phase)
    {
        var testRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ArchiveX.Tests"));
        if (!Path.GetFullPath(work).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("refusing a work folder outside " + testRoot);
        }

        // "walk" (Phase 20 real-app walkthrough): as "rename", plus a RAW + JPEG pair, a sidecar and a PDF that are not part of the
        // killed rename, and the UI language set to English, so the app starts with an interrupted rename and files to work with.
        var walk = phase == "walk";
        var armed = phase is "rename" or "walk";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArchiveXInfrastructure(paths).AddArchiveXApplication().AddArchiveXStorage().AddArchiveXIndexing();
        services.Replace(ServiceDescriptor.Singleton(sp => new ArchiveX.Storage.FileOperations.FileOperationExecutor(
            sp.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationStore>(), sp.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationFileSystem>(),
            sp.GetRequiredService<IContentHasher>(), sp.GetRequiredService<ArchiveX.Application.FileOperations.FileOperationOptions>(),
            NullLogger<ArchiveX.Storage.FileOperations.FileOperationExecutor>.Instance, sp.GetRequiredService<ArchiveX.Application.Security.PathProtection>(),
            new ArchiveX.Storage.FileOperations.FileOperationHooks
            {
                At = (_, seq, p) =>
                {
                    if (Volatile.Read(ref armed))
                    {
                        Say("AT " + p + " " + seq.ToString(CultureInfo.InvariantCulture));
                        if (p == point && seq == 2)
                        {
                            Hang("KILL-ME");
                        }
                    }
                },
            })));
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<ILibraryDatabase>().InitializeAsync();
        var a = Directory.CreateDirectory(Path.Combine(work, "A")).FullName;
        for (var i = 1; i <= 3; i++)
        {
            var data = new byte[64 * 1024 + i];
            new Random(i).NextBytes(data);
            await File.WriteAllBytesAsync(Path.Combine(a, $"çekim {i}.jpg"), data);
        }

        if (walk)
        {
            var extra = Directory.CreateDirectory(Path.Combine(a, "Kamera")).FullName;
            foreach (var (name, size) in new[] { ("DSC_0042.NEF", 90_000), ("DSC_0042.jpg", 30_000), ("dsc_0042.xmp", 900), ("DSC_0043.jpg", 31_000), ("ışık raporu.pdf", 12_000) })
            {
                var data = new byte[size];
                new Random(size).NextBytes(data);
                await File.WriteAllBytesAsync(Path.Combine(name.EndsWith(".pdf", StringComparison.Ordinal) ? a : extra, name), data);
            }

            await provider.GetRequiredService<ArchiveX.Application.Settings.ISettingsService>().UpdateAsync(s => s with { Language = ArchiveX.Application.Settings.LanguagePreference.English });
        }

        var source = await provider.GetRequiredService<ArchiveX.Application.Sources.ISourceService>().RegisterAsync(a, "A");
        await provider.GetRequiredService<ArchiveX.Application.Sources.ISourceService>().RegisterAsync(Directory.CreateDirectory(Path.Combine(work, "B")).FullName, "B");
        await provider.GetRequiredService<ArchiveX.Application.Sources.IFolderScanner>().ScanAsync(source.Id, null);
        var catalog = provider.GetRequiredService<ILibraryCatalog>();
        var targets = new List<ArchiveX.Application.FileOperations.OperationTarget>();
        for (var i = 1; i <= 3; i++)
        {
            targets.Add(new((await catalog.FindByPathAsync(Path.Combine(a, $"çekim {i}.jpg")))!.Id));
        }

        var service = provider.GetRequiredService<ArchiveX.Application.FileOperations.IFileOperationService>();
        var scheduler = provider.GetRequiredService<ArchiveX.Application.Jobs.JobScheduler>();
        await scheduler.StartAsync();
        var rename = await service.PlanAsync(new ArchiveX.Application.FileOperations.FileOperationRequest(ArchiveX.Domain.FileOperations.FileOperationKind.Rename, targets)
        {
            Rename = new ArchiveX.Application.FileOperations.RenameSpec { Template = "Kapadokya {n:2}" },
        });
        Say("RENAME " + rename.Id.ToString("D"));
        await scheduler.WaitForSettledAsync(await service.ApproveAsync(rename.Id));
        Volatile.Write(ref armed, true);
        var undo = await service.PlanAsync(new ArchiveX.Application.FileOperations.FileOperationRequest(ArchiveX.Domain.FileOperations.FileOperationKind.Undo, [])
        {
            UndoOf = rename.Id,
        });
        Say("UNDO " + undo.Id.ToString("D"));
        await scheduler.WaitForSettledAsync(await service.ApproveAsync(undo.Id));
        Say("ALL-DONE");
    }

    private static void Say(string line) => Console.Out.WriteLine(line);

    private static void Hang(string line)
    {
        Say(line);
        Thread.Sleep(Timeout.Infinite);
    }

    /// <summary>Commits one item per transaction forever, announcing each commit after it returned.</summary>
    private static async Task CommitLoopAsync(AppPaths paths)
    {
        var provider = await OpenAsync(paths);
        var catalog = provider.GetRequiredService<ILibraryCatalog>();
        var existing = await catalog.CountItemsAsync(new ItemQuery());
        for (var i = (int)existing; ; i++)
        {
            await catalog.AddItemAsync(new NewLibraryItem($"item-{i:D6}.txt", i) { Description = "crash test " + i },
                new NewReferencedLocation(Path.Combine(paths.Root, "files", $"item-{i:D6}.txt"), i));
            Say("COMMITTED " + (i + 1).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Seeds a catalog, then starts a backup that stops (alive) in the middle of copying pages.</summary>
    private static async Task BackupAsync(AppPaths paths)
    {
        var provider = await OpenAsync(paths);
        var catalog = provider.GetRequiredService<ILibraryCatalog>();
        for (var i = 0; i < 300; i++)
        {
            await catalog.AddItemAsync(new NewLibraryItem($"b-{i}.txt", i) { Description = new string('x', 400) }, new NewReferencedLocation(Path.Combine(paths.Root, "files", $"b-{i}.txt"), i));
        }

        var health = (DatabaseHealthService)provider.GetRequiredService<IDatabaseHealth>();
        health.BackupHooks = new BackupHooks { PagesPerStep = 1, AfterStep = pages => { if (pages == 5) { Hang("BACKUP-COPYING"); } } };
        await health.CreateVerifiedBackupAsync("manual", null, CancellationToken.None);
        Say("BACKUP-DONE");
    }

    /// <summary>Prepares a scheduled restore, closes the library like a restart, and applies it, stopping at <paramref name="step"/>.</summary>
    private static async Task RestoreAsync(AppPaths paths, string step)
    {
        var provider = await OpenAsync(paths);
        var catalog = provider.GetRequiredService<ILibraryCatalog>();
        for (var i = 0; i < 20; i++)
        {
            await catalog.AddItemAsync(new NewLibraryItem($"r-{i}.txt", i), new NewReferencedLocation(Path.Combine(paths.Root, "files", $"r-{i}.txt"), i));
        }

        var health = provider.GetRequiredService<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual");
        for (var i = 20; i < 22; i++)
        {
            await catalog.AddItemAsync(new NewLibraryItem($"r-{i}.txt", i), new NewReferencedLocation(Path.Combine(paths.Root, "files", $"r-{i}.txt"), i));
        }

        await health.ScheduleRestoreAsync(backup);
        await provider.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Say("SCHEDULED");
        DatabaseRestorer.ApplyPendingRestore(paths, DateTimeOffset.UtcNow, NullLogger.Instance, EmbeddedMigrations.All,
            new RestoreHooks { At = s => { if (s == step) { Hang("AT " + s); } } });
        Say("RESTORE-DONE");
    }

    /// <summary>Imports a file and stops (alive) either during the copy or after the blob is in place but before the catalog commit.</summary>
    private static async Task ImportAsync(AppPaths paths, string file, bool blockAfterFinalize)
    {
        var hooks = blockAfterFinalize
            ? new ImporterHooks { AfterFinalize = _ => Hang("FINALIZED") }
            : new ImporterHooks { CreateStaging = (path, size) => new HangingStream(ManagedImporter.DefaultCreateStaging(path, size)) };
        var provider = await OpenAsync(paths, hooks);
        await provider.GetRequiredService<IManagedImporter>().ImportAsync(new ImportRequest(file));
        Say("IMPORT-DONE");
    }

    /// <summary>Writes the first buffer to disk, announces it, then blocks forever (the kill arrives mid-copy).</summary>
    private sealed class HangingStream(Stream inner) : Stream
    {
        private bool _wrote;

        public override bool CanRead => false;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            if (!_wrote)
            {
                _wrote = true;
                inner.Flush();
                Hang("COPYING");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
