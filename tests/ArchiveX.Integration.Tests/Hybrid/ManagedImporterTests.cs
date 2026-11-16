using System.Security.Cryptography;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Storage.Import;
using ArchiveX.Storage.Vault;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Integration.Tests.Hybrid;

public class ManagedImporterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ManagedImporter Importer(TestLibrary lib, ImporterHooks? hooks = null) =>
        new(lib.Get<IManagedStorageLocation>(), lib.Get<IImportJournal>(), lib.Get<IContentHasher>(), lib.Get<IClock>(),
            NullLogger<ManagedImporter>.Instance, hooks ?? new ImporterHooks());

    private static async Task<VaultLayout> Vault(TestLibrary lib) => new(await lib.Get<IManagedStorageLocation>().GetRootAsync(Ct));

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string[] StagingFiles(VaultLayout vault) =>
        Directory.Exists(vault.Staging) ? Directory.GetFiles(vault.Staging) : [];

    private static async Task<ImportJobRecord> SingleJob(TestLibrary lib) =>
        Assert.Single(await lib.Get<IImportJournal>().GetRecentAsync(10, Ct));

    [Fact]
    public async Task Import_copies_verifies_and_leaves_the_original_untouched()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "Sözleşme 2026.pdf"), 3 * 1024 * 1024 + 17, 7);
        var before = HybridFixture.Snapshot(lib.Directory.Combine("in"));
        var stages = new List<ImportStage>();

        var result = await lib.Get<IManagedImporter>().ImportAsync(
            new ImportRequest(source) { Description = "imzalı" }, new SyncProgress<ImportProgress>(p => stages.Add(p.Stage)), Ct);

        Assert.Equal(before, HybridFixture.Snapshot(lib.Directory.Combine("in")));
        Assert.False(result.Deduplicated);
        Assert.Equal(Sha(source), result.Hash.Value);

        var vault = await Vault(lib);
        var blob = vault.BlobPath(result.Hash);
        Assert.Equal(Sha(source), Sha(blob));
        Assert.True(File.GetAttributes(blob).HasFlag(FileAttributes.ReadOnly));
        Assert.Empty(StagingFiles(vault));

        Assert.Equal("Sözleşme 2026.pdf", result.Item.DisplayName);
        Assert.Equal("imzalı", result.Item.Description);
        Assert.Equal(StoragePresence.Managed, result.Item.Storage);
        Assert.Equal(result.Hash, result.Item.ContentHash);
        var location = Assert.Single(await lib.Catalog.GetLocationsAsync(result.Item.Id, Ct));
        Assert.Equal(StorageKind.Managed, location.Kind);
        Assert.Equal(result.Hash, location.BlobHash);

        var job = await SingleJob(lib);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(result.Item.Id, job.ItemId);
        Assert.Contains(ImportStage.Copying, stages);
        Assert.Contains(ImportStage.Verifying, stages);
        Assert.Equal(ImportStage.Completed, stages[^1]);
    }

    [Fact]
    public async Task Same_content_is_stored_once_but_items_stay_independent()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var a = HybridFixture.WriteFile(lib.Directory.Combine("in", "a.bin"), 50_000, 1);
        var b = lib.Directory.Combine("in", "copy-of-a.bin");
        File.Copy(a, b);
        var importer = lib.Get<IManagedImporter>();

        var first = await importer.ImportAsync(new ImportRequest(a), null, Ct);
        var second = await importer.ImportAsync(new ImportRequest(b), null, Ct);

        Assert.True(second.Deduplicated);
        Assert.NotEqual(first.Item.Id, second.Item.Id);
        Assert.Equal(first.Hash, second.Hash);
        Assert.Single(Directory.GetFiles((await Vault(lib)).Blobs, "*", SearchOption.AllDirectories));
        Assert.Equal(2, await lib.Catalog.GetBlobReferenceCountAsync(first.Hash, Ct));
        var stats = await lib.Statistics.GetAsync(Ct);
        Assert.Equal(50_000, stats.ManagedStoredBytes);
        Assert.Equal(2, stats.ManagedItemCount);
    }

    [Fact]
    public async Task Referenced_item_can_gain_a_managed_copy_and_survives_loss_of_the_original()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var root = Directory.CreateDirectory(lib.Directory.Combine("Belgeler")).FullName;
        var file = HybridFixture.WriteFile(Path.Combine(root, "tapu.pdf"), 4096, 3);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        var item = (await lib.Catalog.FindByPathAsync(file, Ct))!;

        var result = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(file) { AttachToItemId = item.Id }, null, Ct);

        Assert.Equal(item.Id, result.Item.Id);
        Assert.Equal(StoragePresence.Both, result.Item.Storage);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));

        File.Delete(file); // the user deletes the original outside ArchiveX
        await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);

        var after = (await lib.Catalog.GetItemAsync(item.Id, Ct))!;
        Assert.Equal(AvailabilityStatus.Available, after.Availability); // the managed copy still exists
        var locations = await lib.Catalog.GetLocationsAsync(item.Id, Ct);
        Assert.Equal(AvailabilityStatus.Missing, locations.Single(l => l.Kind == StorageKind.Referenced).Availability);
        Assert.Equal(AvailabilityStatus.Available, locations.Single(l => l.Kind == StorageKind.Managed).Availability);
    }

    [Fact]
    public async Task Insufficient_space_is_detected_before_anything_is_written()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "big.bin"), 10_000);
        var importer = Importer(lib, new ImporterHooks { FreeSpace = _ => 1024 });

        var ex = await Assert.ThrowsAsync<ImportException>(() => importer.ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.InsufficientSpace, ex.Reason);
        Assert.Empty(await lib.Get<IImportJournal>().GetRecentAsync(10, Ct));
        Assert.Empty(StagingFiles(await Vault(lib)));
    }

    [Fact]
    public async Task Disk_full_during_copy_removes_partial_data_and_records_failure()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "video.mp4"), 5 * 1024 * 1024);
        var before = HybridFixture.Snapshot(lib.Directory.Combine("in"));
        var importer = Importer(lib, new ImporterHooks
        {
            CreateStaging = (path, size) => new FailingStream(ManagedImporter.DefaultCreateStaging(path, size), failAfterBytes: 2 * 1024 * 1024),
        });

        var ex = await Assert.ThrowsAsync<ImportException>(() => importer.ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.DiskFull, ex.Reason);
        var vault = await Vault(lib);
        Assert.Empty(StagingFiles(vault));
        Assert.False(Directory.Exists(vault.Blobs) && Directory.EnumerateFiles(vault.Blobs, "*", SearchOption.AllDirectories).Any());
        Assert.Equal(JobState.Failed, (await SingleJob(lib)).State);
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(before, HybridFixture.Snapshot(lib.Directory.Combine("in")));
    }

    [Fact]
    public async Task Locked_source_fails_cleanly()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "locked.xlsx"), 1000);
        await using var holder = new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var ex = await Assert.ThrowsAsync<ImportException>(() => lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.SourceUnreadable, ex.Reason);
        Assert.Equal(JobState.Failed, (await SingleJob(lib)).State);
        Assert.Empty(StagingFiles(await Vault(lib)));
    }

    [Fact]
    public async Task Missing_source_and_vault_files_are_rejected_without_a_journal_entry()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var importer = lib.Get<IManagedImporter>();

        var missing = await Assert.ThrowsAsync<ImportException>(() =>
            importer.ImportAsync(new ImportRequest(lib.Directory.Combine("nope.txt")), null, Ct));
        Assert.Equal(ImportFailure.SourceNotFound, missing.Reason);

        var imported = await importer.ImportAsync(new ImportRequest(HybridFixture.WriteFile(lib.Directory.Combine("in", "x.bin"), 10)), null, Ct);
        var blob = (await Vault(lib)).BlobPath(imported.Hash);
        var inside = await Assert.ThrowsAsync<ImportException>(() => importer.ImportAsync(new ImportRequest(blob), null, Ct));
        Assert.Equal(ImportFailure.CatalogRejected, inside.Reason);
        Assert.Single(await lib.Get<IImportJournal>().GetRecentAsync(10, Ct));
    }

    [Fact]
    public async Task Cancellation_during_copy_cleans_up()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "large.iso"), 24 * 1024 * 1024);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var progress = new SyncProgress<ImportProgress>(p =>
        {
            if (p.Stage == ImportStage.Copying)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), progress, cts.Token));

        Assert.Equal(JobState.Cancelled, (await SingleJob(lib)).State);
        Assert.Empty(StagingFiles(await Vault(lib)));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task Corrupted_write_is_caught_by_verification()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "photo.raw"), 100_000);
        var importer = Importer(lib, new ImporterHooks
        {
            CreateStaging = (path, size) => new CorruptingStream(ManagedImporter.DefaultCreateStaging(path, size)),
        });

        var ex = await Assert.ThrowsAsync<ImportException>(() => importer.ImportAsync(new ImportRequest(source), null, Ct));

        Assert.Equal(ImportFailure.VerificationFailed, ex.Reason);
        Assert.Empty(StagingFiles(await Vault(lib)));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task Corrupt_existing_blob_is_quarantined_not_reused_or_deleted()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "doc.pdf"), 20_000, 5);
        var first = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);
        var vault = await Vault(lib);
        var blob = vault.BlobPath(first.Hash);
        File.SetAttributes(blob, FileAttributes.Normal);
        var garbage = new byte[20_000];
        await File.WriteAllBytesAsync(blob, garbage, Ct); // bit rot / external tampering

        var second = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);

        Assert.False(second.Deduplicated);
        Assert.Equal(Sha(source), Sha(blob));
        var quarantined = Assert.Single(Directory.GetFiles(vault.Quarantine));
        Assert.Equal(garbage, await File.ReadAllBytesAsync(quarantined, Ct));
    }

    [Fact]
    public async Task Crash_after_finalize_is_recovered_and_retry_reuses_verified_data()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "archive.zip"), 300_000, 9);
        var crashing = Importer(lib, new ImporterHooks { AfterFinalize = _ => throw new SimulatedCrashException() });

        await Assert.ThrowsAsync<SimulatedCrashException>(() => crashing.ImportAsync(new ImportRequest(source), null, Ct));
        Assert.Equal(JobState.Running, (await SingleJob(lib)).State); // process "died" mid-import
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));

        var report = await lib.Get<IImportRecovery>().RecoverAsync(Ct);

        Assert.Equal(1, report.InterruptedJobs);
        Assert.Equal(1, report.OrphanBlobsKept);
        Assert.Equal(JobState.Interrupted, (await SingleJob(lib)).State);

        var retry = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);
        Assert.True(retry.Deduplicated);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(Sha(source), Sha((await Vault(lib)).BlobPath(retry.Hash)));
    }

    [Fact]
    public async Task Crash_during_copy_leaves_only_staging_data_which_recovery_removes()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "movie.mkv"), 1000);
        var vault = await Vault(lib);
        vault.EnsureCreated();
        var staging = vault.NewStagingPath();
        await lib.Get<IImportJournal>().StartAsync(source, staging, 1000, Ct);
        await File.WriteAllBytesAsync(staging, new byte[300], Ct);                                  // partial copy at crash time
        var stray = vault.NewStagingPath();
        await File.WriteAllBytesAsync(stray, new byte[10], Ct);                                     // staging file without a job
        var foreign = Path.Combine(vault.Staging, "notes.txt");
        await File.WriteAllTextAsync(foreign, "not a staging file", Ct);                            // must never be deleted

        var report = await lib.Get<IImportRecovery>().RecoverAsync(Ct);

        Assert.Equal(1, report.InterruptedJobs);
        Assert.Equal(2, report.StagingFilesRemoved);
        Assert.False(File.Exists(staging));
        Assert.False(File.Exists(stray));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(source));
        Assert.Empty(await lib.Get<IImportJournal>().GetUnfinishedAsync(Ct));

        var again = await lib.Get<IImportRecovery>().RecoverAsync(Ct);
        Assert.Equal(0, again.InterruptedJobs);
    }

    [Fact]
    public async Task Vault_location_can_change_only_while_empty()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var location = lib.Get<IManagedStorageLocation>();
        Assert.Equal(lib.Paths.DefaultVaultDirectory, await location.GetRootAsync(Ct));

        var custom = lib.Directory.Combine("Kasa");
        await location.SetRootAsync(custom, Ct);
        Assert.Equal(custom, await location.GetRootAsync(Ct));

        var result = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(HybridFixture.WriteFile(lib.Directory.Combine("in", "f.txt"), 10)), null, Ct);
        Assert.True(File.Exists(new VaultLayout(custom).BlobPath(result.Hash)));

        await Assert.ThrowsAsync<CatalogConflictException>(() => location.SetRootAsync(lib.Directory.Combine("Other"), Ct));
        Assert.Equal(custom, await location.GetRootAsync(Ct));
    }

    [Fact]
    public async Task Vault_cannot_overlap_a_referenced_folder()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var root = Directory.CreateDirectory(lib.Directory.Combine("Belgeler")).FullName;
        await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);

        await Assert.ThrowsAsync<CatalogConflictException>(() =>
            lib.Get<IManagedStorageLocation>().SetRootAsync(Path.Combine(root, "vault"), Ct));
    }

    [Fact]
    public async Task Larger_file_streams_through_with_bounded_buffer_and_timing_is_reported()
    {
        using var lib = await HybridFixture.CreateLibraryAsync();
        var source = HybridFixture.WriteFile(lib.Directory.Combine("in", "large.bin"), 64 * 1024 * 1024, 11);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);

        watch.Stop();
        Assert.Equal(Sha(source), result.Hash.Value);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Imported 64 MiB (copy + verify + finalize) in {watch.ElapsedMilliseconds:N0} ms");
    }

    private sealed class SimulatedCrashException : Exception;

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    /// <summary>Behaves like a disk that fills up after a number of bytes.</summary>
    private sealed class FailingStream(Stream inner, long failAfterBytes) : DelegatingStream(inner)
    {
        private long _written;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_written + buffer.Length > failAfterBytes)
            {
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
            }

            _written += buffer.Length;
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    /// <summary>Flips one bit of the first write, like faulty hardware.</summary>
    private sealed class CorruptingStream(Stream inner) : DelegatingStream(inner)
    {
        private bool _done;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_done && buffer.Length > 0)
            {
                _done = true;
                var copy = buffer.ToArray();
                copy[0] ^= 0x01;
                await base.WriteAsync(copy, cancellationToken);
                return;
            }

            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private abstract class DelegatingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
