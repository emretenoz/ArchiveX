using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Vault;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 10 fault injection at the import's commit points (journal start, verified mark, finalize rename, catalog commit) and
/// for storage errors (database drive full, source read failure, failed flush). Every case: no partial blob, the catalog
/// unchanged or rolled back, an explained failure, the original untouched — and recovery is idempotent.
/// </summary>
public class StorageFailureTests
{
    /// <summary>Delegating journal that fails chosen steps with a database-full error.</summary>
    private sealed class FailingJournal(IImportJournal inner) : IImportJournal
    {
        public bool FailStart { get; set; }

        public bool FailMarkVerified { get; set; }

        public Task<Guid> StartAsync(string sourcePath, string stagingPath, long expectedSize, CancellationToken cancellationToken = default) =>
            StartAsync(sourcePath, stagingPath, expectedSize, null, cancellationToken);

        public Task<Guid> StartAsync(string sourcePath, string stagingPath, long expectedSize, Guid? backgroundJobId, CancellationToken cancellationToken = default) =>
            FailStart ? throw new DatabaseFullException() : inner.StartAsync(sourcePath, stagingPath, expectedSize, backgroundJobId, cancellationToken);

        public Task<IReadOnlyList<ImportJobRecord>> GetForBackgroundJobAsync(Guid backgroundJobId, CancellationToken cancellationToken = default) =>
            inner.GetForBackgroundJobAsync(backgroundJobId, cancellationToken);

        public Task MarkVerifiedAsync(Guid jobId, ContentHash hash, CancellationToken cancellationToken = default) =>
            FailMarkVerified ? throw new DatabaseFullException() : inner.MarkVerifiedAsync(jobId, hash, cancellationToken);

        public Task<LibraryItem> CommitAsync(Guid jobId, ImportCommit commit, CancellationToken cancellationToken = default) => inner.CommitAsync(jobId, commit, cancellationToken);

        public Task EndAsync(Guid jobId, JobState state, string reason, CancellationToken cancellationToken = default) => inner.EndAsync(jobId, state, reason, cancellationToken);

        public Task<IReadOnlyList<ImportJobRecord>> GetUnfinishedAsync(CancellationToken cancellationToken = default) => inner.GetUnfinishedAsync(cancellationToken);

        public Task<IReadOnlyList<ImportJobRecord>> GetRecentAsync(int limit, CancellationToken cancellationToken = default) => inner.GetRecentAsync(limit, cancellationToken);
    }

    private sealed class FailingStream(Stream inner, long failAfterBytes, Func<Exception> failure, bool failFlush = false) : Stream
    {
        private long _done;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => inner.CanWrite;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush()
        {
            if (failFlush)
            {
                throw failure();
            }

            inner.Flush();
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => failFlush ? throw failure() : inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_done >= failAfterBytes)
            {
                throw failure();
            }

            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, failAfterBytes - _done)], cancellationToken);
            _done += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private static Action<IServiceCollection> With(ImporterHooks hooks, Func<IImportJournal, IImportJournal>? journal = null) => s =>
        s.Replace(ServiceDescriptor.Singleton(sp => new ManagedImporter(
            sp.GetRequiredService<IManagedStorageLocation>(),
            journal is null ? sp.GetRequiredService<IImportJournal>() : journal(sp.GetRequiredService<IImportJournal>()),
            sp.GetRequiredService<IContentHasher>(), sp.GetRequiredService<IClock>(), NullLogger<ManagedImporter>.Instance, hooks, sp.GetRequiredService<BlobGate>())));

    private static (bool Ok, long Violations) Health(TestLibrary lib)
    {
        using var c = lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        var ok = (string)command.ExecuteScalar()! == "ok";
        command.CommandText = "SELECT count(*) FROM pragma_foreign_key_check";
        return (ok, (long)command.ExecuteScalar()!);
    }

    private static void LimitDatabaseGrowth(TestLibrary lib, Func<bool> active) =>
        lib.Connections.OnOpen = c =>
        {
            using var command = c.CreateCommand();
            command.CommandText = "PRAGMA page_count";
            var pages = (long)command.ExecuteScalar()!;
            command.CommandText = "PRAGMA max_page_count = " + (active() ? pages : 1_000_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            command.ExecuteScalar();
        };

    private static string Words(int count, int seed)
    {
        var random = new Random(seed);
        return string.Join(' ', Enumerable.Range(0, count).Select(_ => new string(Enumerable.Range(0, 8).Select(_ => (char)('a' + random.Next(26))).ToArray())));
    }

    [Fact]
    public async Task A_full_database_drive_rolls_back_the_write_and_reports_disk_full()
    {
        using var lib = await CreateAsync(start: false);
        await lib.AddReferencedAsync("a.txt");
        var full = true;
        LimitDatabaseGrowth(lib, () => full);

        var ex = await Assert.ThrowsAsync<DatabaseFullException>(() =>
            lib.Catalog.AddItemAsync(new NewLibraryItem("big.txt", 1) { Description = Words(1100, 1) }, new NewReferencedLocation(lib.PathFor("big.txt"), 1), Ct));

        Assert.Equal("io.disk-full", RetryPolicy.Classify(ex).Code); // permanent: never retried automatically
        Assert.False(RetryPolicy.Classify(ex).Transient);
        full = false;
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct)); // rolled back completely
        Assert.Equal((true, 0L), Health(lib));
    }

    [Fact]
    public async Task A_full_database_drive_at_the_catalog_commit_leaves_no_item_no_partial_blob_and_the_next_import_reuses_the_copy()
    {
        using var dir = new TestDirectory();
        var full = false;
        var lib = await CreateAsync(dir, start: false, configure: With(new ImporterHooks { AfterFinalize = _ => full = true }));
        LimitDatabaseGrowth(lib, () => full);
        var source = HybridFixture.WriteFile(dir.Combine("originals", "rapor.bin"), 80_000, 3);
        var original = HybridFixture.Snapshot(dir.Combine("originals"));

        var ex = await Assert.ThrowsAsync<ImportException>(() =>
            lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source) { Description = Words(1100, 2) }, null, Ct));

        Assert.Equal(ImportFailure.DiskFull, ex.Reason);
        Assert.Contains("library database", ex.Message, StringComparison.Ordinal);
        full = false;
        SqliteConnection.ClearAllPools();
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        var vault = await lib.VaultAsync();
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        var blob = Assert.Single(Directory.EnumerateFiles(vault.Blobs, "*", SearchOption.AllDirectories)); // complete and verified, never partial
        Assert.Equal(80_000, new FileInfo(blob).Length);
        Assert.Equal((true, 0L), Health(lib));
        Assert.Equal(original, HybridFixture.Snapshot(dir.Combine("originals")));

        // Space is back. Recovery (whatever the journal recorded) then a new import: the verified copy is reused, one item.
        await lib.Get<IImportRecovery>().RecoverAsync(Ct);
        var second = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);
        Assert.True(second.Deduplicated);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        lib.CloseKeepingFiles();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_full_database_drive_at_the_journal_steps_writes_nothing_or_removes_the_staging_copy(bool failStart, bool failMarkVerified)
    {
        using var dir = new TestDirectory();
        FailingJournal? journal = null;
        using var lib = await CreateAsync(dir, start: false, configure: With(new ImporterHooks(), j => journal = new FailingJournal(j) { FailStart = failStart, FailMarkVerified = failMarkVerified }));
        var source = HybridFixture.WriteFile(dir.Combine("originals", "a.bin"), 40_000, 4);

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.DiskFull, ex.Reason);
        var vault = await lib.VaultAsync();
        Assert.True(!Directory.Exists(vault.Staging) || !Directory.EnumerateFiles(vault.Staging).Any());
        Assert.True(!Directory.Exists(vault.Blobs) || !Directory.EnumerateFiles(vault.Blobs, "*", SearchOption.AllDirectories).Any());
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        var recent = await lib.Get<IImportJournal>().GetRecentAsync(10, Ct);
        Assert.Equal(failStart ? 0 : 1, recent.Count); // "not started" writes no journal row at all
        Assert.All(recent, r => Assert.Equal(JobState.Failed, r.State));
    }

    [Fact]
    public async Task A_kill_between_finalize_and_commit_is_recovered_once_and_a_second_recovery_changes_nothing()
    {
        using var dir = new TestDirectory();
        var crashed = await CreateAsync(dir, start: false, configure: With(new ImporterHooks { AfterFinalize = _ => throw new BackupRestoreTests.SimulatedKill() }));
        var source = HybridFixture.WriteFile(dir.Combine("originals", "a.bin"), 30_000, 5);
        await Assert.ThrowsAsync<BackupRestoreTests.SimulatedKill>(() => crashed.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));
        crashed.CloseKeepingFiles();

        using var lib = await CreateAsync(dir, start: false);
        var first = await lib.Get<IImportRecovery>().RecoverAsync(Ct);
        var afterFirst = BackupRestoreTests.Fingerprint(lib.Paths.DatabaseFile);
        var vault = await lib.VaultAsync();
        var vaultAfterFirst = HybridFixture.Snapshot(vault.Root);
        var second = await lib.Get<IImportRecovery>().RecoverAsync(Ct);

        Assert.Equal((1, 1), (first.InterruptedJobs, first.OrphanBlobsKept));
        Assert.Equal((0, 0, 0), (second.InterruptedJobs, second.StagingFilesRemoved, second.OrphanBlobsKept));
        Assert.Equal(afterFirst, BackupRestoreTests.Fingerprint(lib.Paths.DatabaseFile));
        Assert.Equal(vaultAfterFirst, HybridFixture.Snapshot(vault.Root));
        Assert.Equal(JobState.Interrupted, Assert.Single(await lib.Get<IImportJournal>().GetRecentAsync(10, Ct)).State);
        var again = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);
        Assert.True(again.Deduplicated); // the verified copy from the interrupted import is reused, not duplicated
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task A_source_that_fails_mid_read_leaves_nothing_behind_and_the_original_is_untouched()
    {
        using var dir = new TestDirectory();
        var source = HybridFixture.WriteFile(dir.Combine("originals", "usb.bin"), 3 * 1024 * 1024, 6);
        var original = HybridFixture.Snapshot(dir.Combine("originals"));
        using var lib = await CreateAsync(dir, start: false, configure: With(new ImporterHooks
        {
            // The removable drive disappears after 1 MiB (ERROR_DEVICE_NOT_READY).
            OpenSource = p => new FailingStream(new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read), 1024 * 1024,
                () => new IOException("The device is not ready.", unchecked((int)0x80070015))),
        }));

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.SourceUnreadable, ex.Reason);
        var vault = await lib.VaultAsync();
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        Assert.True(!Directory.Exists(vault.Blobs) || !Directory.EnumerateFiles(vault.Blobs, "*", SearchOption.AllDirectories).Any());
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(original, HybridFixture.Snapshot(dir.Combine("originals")));
        Assert.True(RetryPolicy.Classify((IOException)ex.InnerException!).Transient); // a device that may come back: retryable
    }

    [Fact]
    public async Task A_failed_flush_of_the_staging_copy_fails_the_import_cleanly()
    {
        using var dir = new TestDirectory();
        var source = HybridFixture.WriteFile(dir.Combine("originals", "a.bin"), 200_000, 7);
        using var lib = await CreateAsync(dir, start: false, configure: With(new ImporterHooks
        {
            CreateStaging = (p, size) => new FailingStream(ManagedImporter.DefaultCreateStaging(p, size), long.MaxValue,
                () => new IOException("The request could not be performed because of an I/O device error.", unchecked((int)0x8007045D)), failFlush: true),
        }));

        await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        var vault = await lib.VaultAsync();
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(JobState.Failed, Assert.Single(await lib.Get<IImportJournal>().GetRecentAsync(10, Ct)).State);
    }

    [Fact]
    public async Task A_failed_rename_into_the_vault_commits_nothing_and_deletes_nothing_that_is_not_staging()
    {
        using var dir = new TestDirectory();
        var source = HybridFixture.WriteFile(dir.Combine("originals", "a.bin"), 50_000, 8);
        using var lib = await CreateAsync(dir, start: false);
        var hash = Domain.Integrity.ContentHash.FromBytes(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(source, Ct)));
        var vault = await lib.VaultAsync();
        Directory.CreateDirectory(vault.BlobPath(hash)); // something that is not a blob occupies the target name: the rename fails
        await File.WriteAllTextAsync(Path.Combine(vault.BlobPath(hash), "keep.txt"), "not ArchiveX's", Ct);

        await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        Assert.Equal("not ArchiveX's", await File.ReadAllTextAsync(Path.Combine(vault.BlobPath(hash), "keep.txt"), Ct));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(JobState.Failed, Assert.Single(await lib.Get<IImportJournal>().GetRecentAsync(10, Ct)).State);
    }

    [Fact]
    public async Task A_full_vault_drive_during_a_blob_restore_stops_cleanly()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        var hashes = await lib.ImportAsync(("a.bin", 40_000, 1));
        var vault = await lib.VaultAsync();
        var copy = dir.Combine("my-backup");
        Directory.CreateDirectory(copy);
        File.Copy(vault.BlobPath(hashes[0]), Path.Combine(copy, "a.bin"));
        File.SetAttributes(vault.BlobPath(hashes[0]), FileAttributes.Normal);
        File.Delete(vault.BlobPath(hashes[0]));
        lib.CloseKeepingFiles();
        using var full = await CreateAsync(dir, configure: With(new ImporterHooks { FreeSpace = _ => 1 }));

        var job = await full.RunAsync(JobRequests.RestoreBlobs(copy));

        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("full", job.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(vault.BlobPath(hashes[0])));
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        Assert.True(File.Exists(Path.Combine(copy, "a.bin"))); // the user's copy is only read
    }
}
