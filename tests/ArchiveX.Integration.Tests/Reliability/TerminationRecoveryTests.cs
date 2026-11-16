using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Vault;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Failure injection: the process "dies" (the service provider is torn down without a graceful stop, leaving rows Running)
/// during imports and during hashing; disk full during an import batch. Every scenario restarts on the same files.
/// </summary>
public class TerminationRecoveryTests
{
    /// <summary>Delegates to a real staging stream but blocks the first write until released (to "kill" mid-copy).</summary>
    private sealed class GatedStream(Stream inner, TaskCompletionSource reached, Task gate) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override void Flush() => inner.Flush();

        /// <summary>What the OS does when the process dies: the handle is closed.</summary>
        public void Kill() => inner.Dispose();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            reached.TrySetResult();
            // Deliberately ignores cancellation: a killed process does not unwind and clean up after itself.
            await gate;
            await inner.WriteAsync(buffer, cancellationToken);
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

    private sealed class FullDiskStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        /// <summary>What the OS does when the process dies: the handle is closed.</summary>
        public void Kill() => inner.Dispose();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw Full();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => throw Full();

        private static IOException Full() => new("There is not enough space on the disk.", unchecked((int)0x80070070));

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static Action<IServiceCollection> WithImporterHooks(Func<string, long, Stream> createStaging) => s =>
        s.Replace(ServiceDescriptor.Singleton(sp => new ManagedImporter(
            sp.GetRequiredService<IManagedStorageLocation>(), sp.GetRequiredService<IImportJournal>(), sp.GetRequiredService<IContentHasher>(),
            sp.GetRequiredService<IClock>(), NullLogger<ManagedImporter>.Instance, new ImporterHooks { CreateStaging = createStaging },
            sp.GetRequiredService<BlobGate>())));

    private static List<ImportBatchFile> Files(TestDirectory dir, int count) =>
        Enumerable.Range(0, count)
            .Select(i => new ImportBatchFile(HybridFixture.WriteFile(dir.Combine("originals", $"belge-{i}.bin"), 50_000 + i, 100 + i)))
            .ToList();

    private static async Task RecoverAndStartAsync(TestLibrary lib)
    {
        // Same order as the app: per-file import recovery, then the scheduler's reconciliation.
        await lib.Get<IImportRecovery>().RecoverAsync(Ct);
        await lib.Get<JobScheduler>().StartAsync(Ct);
    }

    [Fact]
    public async Task Termination_during_an_import_batch_is_recovered_and_resumed_without_duplicates()
    {
        using var dir = new TestDirectory();
        var files = Files(dir, 4);
        var originals = HybridFixture.Snapshot(dir.Combine("originals"));
        var reached = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var writes = 0;
        GatedStream? stuck = null;
        var crashed = await CreateAsync(dir, configure: WithImporterHooks((path, size) =>
        {
            if (Interlocked.Increment(ref writes) != 3)
            {
                return ManagedImporter.DefaultCreateStaging(path, size);
            }

            stuck = new GatedStream(ManagedImporter.DefaultCreateStaging(path, size), reached, never.Task);
            return stuck;
        }));
        var job = (await crashed.Get<JobScheduler>().EnqueueAsync(JobRequests.Import(files, "4 files"), Ct)).Job;
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct); // third file is being copied
        var vault = await crashed.VaultAsync();
        Assert.Single(Directory.EnumerateFiles(vault.Staging));
        crashed.CloseKeepingFiles(); // the process dies mid-copy...
        stuck!.Kill();               // ...and the OS closes its file handles

        using var lib = await CreateAsync(dir, start: false);
        await RecoverAndStartAsync(lib);

        var interrupted = (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!;
        Assert.Equal(JobState.Interrupted, interrupted.State); // imports wait for the user
        Assert.Empty(Directory.EnumerateFiles(vault.Staging)); // the partial copy was removed
        Assert.Equal(2, (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Count);

        Assert.True(await lib.Get<IJobScheduler>().ResumeAsync(job.Id, Ct));
        var done = await lib.Get<JobScheduler>().WaitAsync(job.Id, TimeSpan.FromMinutes(1));

        Assert.Equal(JobState.Completed, done.State);
        var result = JsonSerializer.Deserialize<ImportBatchResult>(done.ResultJson!, JobJson.Options)!;
        Assert.Equal((4, 0, 4), (result.Imported, result.Failed, result.Total));
        Assert.Equal(4, (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Count);
        Assert.Equal(4, (await lib.Get<IIntegrityStore>().GetBlobCountsAsync(Ct)).Total);
        Assert.Equal(originals, HybridFixture.Snapshot(dir.Combine("originals"))); // originals never modified
        var journal = await lib.Get<IImportJournal>().GetForBackgroundJobAsync(job.Id, Ct);
        Assert.Contains(journal, j => j.State == JobState.Interrupted);
        Assert.Equal(4, journal.Count(j => j.State == JobState.Completed));
    }

    [Fact]
    public async Task A_file_committed_just_before_termination_is_not_imported_twice()
    {
        using var dir = new TestDirectory();
        var files = Files(dir, 2);
        var crashed = await CreateAsync(dir, start: false);
        var store = crashed.Get<IJobStore>();
        var job = (await store.EnqueueAsync(new NewJobRecord(JobRequests.Import(files, "2 files"), JobResourceClass.Disk, 2), Ct)).Job;
        Assert.NotNull(await store.TryClaimAsync(job.Id, crashed.Clock.UtcNow, Ct));

        // The batch committed file 0 (journal row linked to the job) and died before its checkpoint was written.
        await crashed.Get<IManagedImporter>().ImportAsync(new ImportRequest(files[0].Path) { BackgroundJobId = job.Id }, null, Ct);
        crashed.CloseKeepingFiles();

        using var lib = await CreateAsync(dir, start: false);
        await RecoverAndStartAsync(lib);
        await lib.Get<IJobScheduler>().ResumeAsync(job.Id, Ct);
        var done = await lib.Get<JobScheduler>().WaitAsync(job.Id, TimeSpan.FromMinutes(1));

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(2, (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Count); // not 3
        Assert.Equal(2, JsonSerializer.Deserialize<ImportBatchResult>(done.ResultJson!, JobJson.Options)!.Imported);
    }

    [Fact]
    public async Task One_unreadable_file_does_not_stop_the_batch()
    {
        using var dir = new TestDirectory();
        var files = Files(dir, 3);
        files.Insert(1, new ImportBatchFile(dir.Combine("originals", "does-not-exist.bin")));
        using var lib = await CreateAsync(dir);

        var done = await lib.RunAsync(JobRequests.Import(files, "4 files"));

        Assert.Equal(JobState.Completed, done.State);
        var result = JsonSerializer.Deserialize<ImportBatchResult>(done.ResultJson!, JobJson.Options)!;
        Assert.Equal((3, 1), (result.Imported, result.Failed));
        var error = Assert.Single(await lib.Get<IJobStore>().GetErrorsAsync(done.Id, 10, Ct));
        Assert.Equal(JobErrorSeverity.Item, error.Severity);
        Assert.Equal("import.SourceNotFound", error.Code);
    }

    [Fact]
    public async Task A_full_vault_drive_stops_the_batch_and_leaves_the_rest_untouched()
    {
        using var dir = new TestDirectory();
        var files = Files(dir, 3);
        var originals = HybridFixture.Snapshot(dir.Combine("originals"));
        var creates = 0;
        using var lib = await CreateAsync(dir, configure: WithImporterHooks((path, size) =>
            Interlocked.Increment(ref creates) == 2 ? new FullDiskStream(ManagedImporter.DefaultCreateStaging(path, size)) : ManagedImporter.DefaultCreateStaging(path, size)));

        var done = await lib.RunAsync(JobRequests.Import(files, "3 files"));

        Assert.Equal(JobState.Failed, done.State);
        Assert.Contains("full", done.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, creates); // the third file was never attempted
        Assert.Single((await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items);
        Assert.Empty(Directory.EnumerateFiles((await lib.VaultAsync()).Staging));
        Assert.Equal(originals, HybridFixture.Snapshot(dir.Combine("originals")));
        var errors = await lib.Get<IJobStore>().GetErrorsAsync(done.Id, 10, Ct);
        Assert.Contains(errors, e => e.Code == "io.disk-full" && e.Severity == JobErrorSeverity.Permanent);
        Assert.Equal(1, done.Attempt); // disk full is never retried automatically
    }

    [Fact]
    public async Task Termination_during_hashing_resumes_verification_from_its_checkpoint()
    {
        using var dir = new TestDirectory();
        var crashed = await CreateAsync(dir);
        await crashed.ImportAsync(Enumerable.Range(0, 20).Select(i => ($"v{i}.bin", 64 * 1024, i)).ToArray());
        var scheduler = crashed.Get<JobScheduler>();
        var progressed = new TaskCompletionSource();
        scheduler.JobChanged += (_, e) =>
        {
            if (e.LiveProgress is { ItemsDone: >= 6 })
            {
                progressed.TrySetResult();
            }
        };
        var job = (await scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false, throttleMiBPerSecond: 1), Ct)).Job;
        await progressed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var atCrash = (await crashed.Get<IJobStore>().GetAsync(job.Id, Ct))!;
        Assert.Equal(JobState.Running, atCrash.State);
        crashed.CloseKeepingFiles(); // killed while hashing
        await JobTestKit.WaitUntilAsync(() => Task.FromResult(scheduler.ExecutingCount == 0)); // the "dead" handler has unwound

        using var lib = await CreateAsync(dir, start: false);
        Assert.Equal(JobState.Running, (await lib.Get<IJobStore>().GetAsync(job.Id, Ct))!.State); // nothing was recorded at "death"
        await RecoverAndStartAsync(lib); // verification resumes automatically
        var done = await lib.Get<JobScheduler>().WaitAsync(job.Id, TimeSpan.FromMinutes(2));

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(2, done.Attempt);
        var run = (await lib.Get<IIntegrityStore>().GetLatestRunAsync(IntegrityTargets.Vault, Ct))!;
        var details = JsonSerializer.Deserialize<VaultRunDetails>(run.DetailsJson!, JobJson.Options)!;
        Assert.Equal(20, details.Verified);
        Assert.InRange(details.Checked, 20, 21);
        Assert.True(atCrash.ItemsDone >= 5, "progress before the crash was durable");
    }
}
