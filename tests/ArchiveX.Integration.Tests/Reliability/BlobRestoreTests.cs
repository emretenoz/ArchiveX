using System.Text.Json;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 10 acceptance: a blob restored from a user copy is accepted only after SHA-256 verification. The copy is only read;
/// a damaged blob being replaced goes to quarantine; links in the copy folder are not followed; unmatched blobs are reported as
/// not recoverable from that folder.
/// </summary>
public class BlobRestoreTests
{
    private static BlobRestoreResult Result(JobRecord job) => JsonSerializer.Deserialize<BlobRestoreResult>(job.ResultJson!, JobJson.Options)!;

    [Fact]
    public async Task A_missing_blob_is_restored_from_a_user_copy_only_after_its_sha256_matches()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("foto.jpg", 120_000, 1), ("belge.pdf", 90_000, 2));
        var vault = await lib.VaultAsync();
        var copy = lib.Directory.Combine("Yedek Diskim");
        HybridFixture.WriteFile(Path.Combine(copy, "eski", "foto (1).jpg"), 120_000, 1);   // the right bytes under another name
        HybridFixture.WriteFile(Path.Combine(copy, "benzer.jpg"), 120_000, 77);             // same size, different bytes: rejected
        var copyBefore = FileLinks.Fingerprint(copy);
        File.SetAttributes(vault.BlobPath(hashes[0]), FileAttributes.Normal);
        File.Delete(vault.BlobPath(hashes[0])); // lost outside ArchiveX

        var job = await lib.RunAsync(JobRequests.RestoreBlobs(copy));

        Assert.Equal(JobState.Completed, job.State);
        var result = Result(job);
        Assert.Equal((1, 1, 0), (result.Needed, result.Restored, result.NotFound));
        Assert.True(File.Exists(vault.BlobPath(hashes[0])));
        Assert.Equal(hashes[0], ContentHash.FromBytes(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(vault.BlobPath(hashes[0]), Ct))));
        Assert.True(File.GetAttributes(vault.BlobPath(hashes[0])).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(copyBefore, FileLinks.Fingerprint(copy)); // the user's copy is never changed
        var blob = (await lib.Get<IIntegrityStore>().GetBlobsAsync(null, 10, Ct)).Single(b => b.Hash == hashes[0]);
        Assert.Equal(BlobVerificationStatus.Verified, blob.Status);
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
    }

    [Fact]
    public async Task A_corrupted_blob_is_replaced_from_a_verified_copy_and_the_damaged_file_is_quarantined_not_deleted()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("a.bin", 64_000, 3));
        var vault = await lib.VaultAsync();
        Corrupt(vault.BlobPath(hashes[0]));
        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        Assert.Equal(1, (await lib.Get<IIntegrityStore>().GetBlobCountsAsync(Ct)).Corrupted);
        var copy = lib.Directory.Combine("copy");
        HybridFixture.WriteFile(Path.Combine(copy, hashes[0].Value), 64_000, 3); // a copy of the vault folder: named by hash

        var job = await lib.RunAsync(JobRequests.RestoreBlobs(copy));

        Assert.Equal(1, Result(job).Restored);
        var quarantined = Assert.Single(Directory.EnumerateFiles(vault.Quarantine));
        Assert.StartsWith(hashes[0].Value, Path.GetFileName(quarantined), StringComparison.Ordinal);
        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        Assert.Equal(0, (await lib.Get<IIntegrityStore>().GetBlobCountsAsync(Ct)).Problems);
    }

    [Fact]
    public async Task Without_a_matching_copy_nothing_changes_and_the_blob_is_reported_as_not_recoverable_from_that_folder()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("a.bin", 30_000, 4));
        var vault = await lib.VaultAsync();
        File.SetAttributes(vault.BlobPath(hashes[0]), FileAttributes.Normal);
        File.Delete(vault.BlobPath(hashes[0]));
        var copy = lib.Directory.Combine("unrelated");
        HybridFixture.WriteFile(Path.Combine(copy, "x.bin"), 30_000, 99);

        var result = Result(await lib.RunAsync(JobRequests.RestoreBlobs(copy)));

        Assert.Equal((1, 0, 1), (result.Needed, result.Restored, result.NotFound));
        Assert.Contains(hashes[0].Value, result.NotRestoredSample);
        Assert.False(File.Exists(vault.BlobPath(hashes[0])));
    }

    [Fact]
    public async Task Links_in_the_copy_folder_are_not_followed_and_the_vault_itself_is_refused_as_a_source()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("a.bin", 30_000, 5));
        var vault = await lib.VaultAsync();
        var elsewhere = lib.Directory.Combine("elsewhere");
        HybridFixture.WriteFile(Path.Combine(elsewhere, "a.bin"), 30_000, 5);
        var copy = lib.Directory.Combine("copy");
        Directory.CreateDirectory(copy);
        FileLinks.CreateJunction(Path.Combine(copy, "link"), elsewhere);
        File.SetAttributes(vault.BlobPath(hashes[0]), FileAttributes.Normal);
        File.Delete(vault.BlobPath(hashes[0]));

        var viaLink = Result(await lib.RunAsync(JobRequests.RestoreBlobs(copy)));
        var fromVault = await lib.RunAsync(JobRequests.RestoreBlobs(vault.Root));

        Assert.Equal(0, viaLink.Restored); // the junction was not entered
        Assert.Equal(JobState.Failed, fromVault.State);
        Assert.False(File.Exists(vault.BlobPath(hashes[0])));
        Directory.Delete(Path.Combine(copy, "link")); // remove the junction before the directory is cleaned up
    }
}
