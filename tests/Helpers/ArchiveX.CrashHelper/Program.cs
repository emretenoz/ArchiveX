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
            NullLogger<ArchiveX.Storage.FileOperations.FileOperationExecutor>.Instance,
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
