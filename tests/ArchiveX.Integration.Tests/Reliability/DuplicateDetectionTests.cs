using ArchiveX.Application.Catalog;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

public class DuplicateDetectionTests
{
    private static async Task<Guid> RegisterAndScanAsync(TestLibrary lib, string root)
    {
        var source = await lib.Get<ISourceService>().RegisterAsync(root, null, Ct);
        var job = await lib.RunAsync(JobRequests.Scan(source.Id, "src"));
        Assert.Equal(JobState.Completed, job.State);
        return source.Id;
    }

    private static string Write(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] Bytes(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task Scanning_never_hashes_referenced_files()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("src");
        Write(Path.Combine(root, "a.bin"), Bytes(1000, 1));
        Write(Path.Combine(root, "b.bin"), Bytes(1000, 1));
        await RegisterAndScanAsync(lib, root);

        using var c = lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = "SELECT count(*) FROM FileLocations WHERE content_hash IS NOT NULL";
        Assert.Equal(0L, (long)command.ExecuteScalar()!);
        Assert.Equal(2, (await lib.Get<IDuplicateCatalog>().GetSummaryAsync(Ct)).CandidatesNeedingHash);
    }

    [Fact]
    public async Task Identical_files_are_grouped_and_same_size_different_content_is_not()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("src");
        var same = Bytes(4096, 1);
        Write(Path.Combine(root, "x", "rapor.pdf"), same);
        Write(Path.Combine(root, "y", "rapor kopya.pdf"), same);
        Write(Path.Combine(root, "z", "baska.pdf"), Bytes(4096, 2)); // same size, different bytes
        var nearly = (byte[])same.Clone();
        nearly[^1] ^= 1;
        Write(Path.Combine(root, "z", "neredeyse.pdf"), nearly); // same size, one bit different
        Write(Path.Combine(root, "unique.txt"), Bytes(123, 3)); // unique size: never hashed
        var before = HybridFixture.Snapshot(root);
        await RegisterAndScanAsync(lib, root);

        var job = await lib.RunAsync(JobRequests.AnalyzeDuplicates());

        Assert.Equal(JobState.Completed, job.State);
        var groups = await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct);
        var group = Assert.Single(groups);
        Assert.Equal(2, group.PhysicalCopies);
        Assert.Equal(2, group.ReferencedCopies);
        Assert.Equal(4096, group.ExtraBytes);
        Assert.Equal(["rapor kopya.pdf", "rapor.pdf"], group.Copies.Select(c => Path.GetFileName(c.Path!)).Order(StringComparer.Ordinal));
        var summary = await lib.Get<IDuplicateCatalog>().GetSummaryAsync(Ct);
        Assert.Equal((1, 1L, 4096L, 0L), (summary.Groups, summary.ExtraCopies, summary.ExtraBytes, summary.CandidatesNeedingHash));
        Assert.Equal(4, job.ItemsDone); // the 123-byte file was never a candidate
        Assert.Equal(before, HybridFixture.Snapshot(root)); // nothing modified, nothing deleted
    }

    [Fact]
    public async Task A_managed_blob_counts_as_one_physical_copy_however_many_items_share_it()
    {
        using var lib = await CreateAsync();
        var data = Bytes(5000, 9);
        var original = Write(lib.Directory.Combine("originals", "foto.jpg"), data);
        var importer = lib.Get<IManagedImporter>();
        await importer.ImportAsync(new ImportRequest(original), null, Ct);
        await importer.ImportAsync(new ImportRequest(original), null, Ct); // second item, same blob (deduplicated)
        var root = lib.Directory.Combine("src");
        Write(Path.Combine(root, "foto-kopya.jpg"), data);
        await RegisterAndScanAsync(lib, root);

        await lib.RunAsync(JobRequests.AnalyzeDuplicates());

        var group = Assert.Single(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct));
        Assert.Equal(2, group.PhysicalCopies); // one blob + one referenced file, not three
        Assert.Equal(1, group.ManagedCopies);
        Assert.Equal(5000, group.ExtraBytes);
        var managed = group.Copies.Single(c => c.Kind == StorageKind.Managed);
        Assert.Equal(2, managed.Items.Count);
        Assert.Null(managed.Path);
        Assert.Equal(1, (await lib.Get<IDuplicateCatalog>().GetSummaryAsync(Ct)).BlobsSharedByItems);
    }

    [Fact]
    public async Task Two_items_sharing_one_blob_are_not_a_duplicate_group()
    {
        using var lib = await CreateAsync();
        var original = Write(lib.Directory.Combine("originals", "a.bin"), Bytes(3000, 4));
        await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(original), null, Ct);
        await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(original), null, Ct);

        await lib.RunAsync(JobRequests.AnalyzeDuplicates());

        Assert.Empty(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct));
    }

    [Fact]
    public async Task Files_changed_since_the_scan_locked_or_offline_are_skipped_not_guessed()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("src");
        var data = Bytes(2048, 5);
        var a = Write(Path.Combine(root, "a.bin"), data);
        var b = Write(Path.Combine(root, "b.bin"), data);
        var c = Write(Path.Combine(root, "c.bin"), data);
        var d = Write(Path.Combine(root, "d.bin"), data);
        await RegisterAndScanAsync(lib, root);
        File.SetLastWriteTimeUtc(b, DateTime.UtcNow.AddHours(1)); // changed after the scan
        File.Delete(c); // gone

        Domain.Jobs.JobState state;
        Guid jobId;
        using (new FileStream(d, FileMode.Open, FileAccess.Read, FileShare.None)) // locked by "another program"
        {
            var job = await lib.RunAsync(JobRequests.AnalyzeDuplicates());
            state = job.State;
            jobId = job.Id;
        }

        Assert.Equal(JobState.Completed, state);
        Assert.Empty(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct)); // only a.bin has a trusted hash
        var errors = await lib.Get<IJobStore>().GetErrorsAsync(jobId, 10, Ct);
        Assert.Contains(errors, e => e.Code == "skip.changed" && e.Target == b);
        Assert.Contains(errors, e => e.Code == "skip.missing" && e.Target == c);
        Assert.Contains(errors, e => e.Code == "skip.locked" && e.Target == d);
        Assert.All(errors, e => Assert.Equal(JobErrorSeverity.Item, e.Severity));
        Assert.True(File.Exists(a) && File.Exists(d));

        // After a rescan and with the lock released, the next analysis completes the picture.
        var sourceId = (await lib.Get<ISourceService>().ListAsync(Ct))[0].Source.Id;
        await lib.RunAsync(JobRequests.Scan(sourceId, "src"));
        await lib.RunAsync(JobRequests.AnalyzeDuplicates());
        Assert.Equal(3, Assert.Single(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct)).PhysicalCopies);
    }

    [Fact]
    public async Task A_hash_stops_counting_when_the_file_changes_after_analysis()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("src");
        var data = Bytes(1024, 6);
        Write(Path.Combine(root, "a.bin"), data);
        var b = Write(Path.Combine(root, "b.bin"), data);
        var sourceId = await RegisterAndScanAsync(lib, root);
        await lib.RunAsync(JobRequests.AnalyzeDuplicates());
        Assert.Single(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct));

        var changed = Bytes(1024, 7);
        await File.WriteAllBytesAsync(b, changed, Ct);
        File.SetLastWriteTimeUtc(b, DateTime.UtcNow.AddMinutes(5));
        await lib.RunAsync(JobRequests.Scan(sourceId, "src"));

        Assert.Empty(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct)); // stale hash no longer trusted
        await lib.RunAsync(JobRequests.AnalyzeDuplicates());
        Assert.Empty(await lib.Get<IDuplicateCatalog>().GetGroupsAsync(null, 50, Ct));
    }

    [Fact]
    public async Task Item_hash_is_filled_for_single_copy_referenced_items()
    {
        using var lib = await CreateAsync();
        var root = lib.Directory.Combine("src");
        var data = Bytes(777, 8);
        Write(Path.Combine(root, "a.bin"), data);
        Write(Path.Combine(root, "b.bin"), data);
        await RegisterAndScanAsync(lib, root);

        await lib.RunAsync(JobRequests.AnalyzeDuplicates());

        var items = (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items;
        Assert.All(items, i => Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)), i.ContentHash.Value));
    }
}
