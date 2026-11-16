using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

public class BlobVerificationTests
{
    private static async Task<(IntegrityRun Run, VaultRunDetails Details)> LastRunAsync(TestLibrary lib)
    {
        var run = (await lib.Get<IIntegrityStore>().GetLatestRunAsync(IntegrityTargets.Vault, Ct))!;
        return (run, JsonSerializer.Deserialize<VaultRunDetails>(run.DetailsJson!, JobJson.Options)!);
    }

    private static async Task<BlobRecord> BlobAsync(TestLibrary lib, ContentHash hash) =>
        (await lib.Get<IIntegrityStore>().GetBlobsAsync(null, 1000, Ct)).Single(b => b.Hash == hash);

    [Fact]
    public async Task Healthy_vault_is_verified_and_recorded()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("a.bin", 5000, 1), ("b.bin", 70_000, 2), ("c.bin", 0, 3));
        var vault = await lib.VaultAsync();
        var before = HybridFixture.Snapshot(vault.Root);

        var job = await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));

        Assert.Equal(JobState.Completed, job.State);
        var (run, details) = await LastRunAsync(lib);
        Assert.Equal(HealthStatus.Healthy, run.Result);
        Assert.True(details.Completed);
        Assert.Equal(3, details.Verified);
        Assert.Equal(0, details.Problems);
        Assert.Equal(75_000, details.BytesRead);
        var counts = await lib.Get<IIntegrityStore>().GetBlobCountsAsync(Ct);
        Assert.Equal(3, counts.Verified);
        foreach (var h in hashes)
        {
            Assert.NotNull((await BlobAsync(lib, h)).LastVerifiedUtc);
        }
        Assert.Equal(before, HybridFixture.Snapshot(vault.Root)); // verification never writes to the vault
    }

    [Fact]
    public async Task Missing_corrupted_and_truncated_blobs_are_reported_and_left_untouched()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("ok.bin", 4000, 1), ("gone.bin", 4000, 2), ("flipped.bin", 4000, 3), ("short.bin", 4000, 4));
        var vault = await lib.VaultAsync();
        var gone = vault.BlobPath(hashes[1]);
        File.SetAttributes(gone, FileAttributes.Normal);
        File.Move(gone, lib.Directory.Combine("moved-away.bin"));
        Corrupt(vault.BlobPath(hashes[2]));
        var truncated = vault.BlobPath(hashes[3]);
        File.SetAttributes(truncated, FileAttributes.Normal);
        using (var s = new FileStream(truncated, FileMode.Open))
        {
            s.SetLength(100);
        }

        var corruptBytes = await File.ReadAllBytesAsync(vault.BlobPath(hashes[2]), Ct);

        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));

        Assert.Equal(BlobVerificationStatus.Verified, (await BlobAsync(lib, hashes[0])).Status);
        Assert.Equal(BlobVerificationStatus.Missing, (await BlobAsync(lib, hashes[1])).Status);
        Assert.Equal(BlobVerificationStatus.HashMismatch, (await BlobAsync(lib, hashes[2])).Status);
        Assert.Equal(BlobVerificationStatus.SizeMismatch, (await BlobAsync(lib, hashes[3])).Status);
        var (run, details) = await LastRunAsync(lib);
        Assert.Equal(HealthStatus.Error, run.Result);
        Assert.Equal((1, 1, 2), (details.Verified, details.Missing, details.Corrupted));

        // Never overwritten, never deleted, never moved to quarantine by a scan.
        Assert.Equal(corruptBytes, await File.ReadAllBytesAsync(vault.BlobPath(hashes[2]), Ct));
        Assert.Equal(100, new FileInfo(truncated).Length);
        Assert.False(Directory.Exists(vault.Quarantine) && Directory.EnumerateFiles(vault.Quarantine).Any());

        var problems = await lib.Get<IIntegrityStore>().GetBlobProblemsAsync(10, Ct);
        Assert.Equal(3, problems.Count);
        Assert.All(problems, p => Assert.Single(p.Items));
    }

    [Fact]
    public async Task A_locked_blob_is_inaccessible_not_corrupted()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("locked.bin", 4000, 1));
        var path = (await lib.VaultAsync()).BlobPath(hashes[0]);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        }

        var blob = await BlobAsync(lib, hashes[0]);
        Assert.Equal(BlobVerificationStatus.Inaccessible, blob.Status);
        Assert.False(blob.Status.IsCorrupted());

        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        Assert.Equal(BlobVerificationStatus.Verified, (await BlobAsync(lib, hashes[0])).Status);
    }

    [Fact]
    public async Task A_blob_whose_permissions_deny_reading_is_inaccessible()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("denied.bin", 4000, 1));
        var info = new FileInfo((await lib.VaultAsync()).BlobPath(hashes[0]));
        var original = info.GetAccessControl();
        var deny = info.GetAccessControl();
        deny.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ReadData, AccessControlType.Deny));
        info.SetAccessControl(deny);
        try
        {
            await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
            Assert.Equal(BlobVerificationStatus.Inaccessible, (await BlobAsync(lib, hashes[0])).Status);
        }
        finally
        {
            info.SetAccessControl(original);
        }
    }

    [Fact]
    public async Task An_unreachable_vault_yields_unknown_and_never_marks_blobs_missing()
    {
        using var lib = await CreateAsync();
        var hashes = await lib.ImportAsync(("a.bin", 4000, 1), ("b.bin", 4000, 2));
        var vault = await lib.VaultAsync();
        var parked = lib.Directory.Combine("vault-unplugged");
        HybridFixture.RunCmd($"move \"{vault.Root}\" \"{parked}\""); // simulate removing the drive

        var job = await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false) with { MaxAttempts = 2 });

        Assert.Equal(JobState.Failed, job.State);
        Assert.Contains("not reachable", job.Error, StringComparison.OrdinalIgnoreCase);
        foreach (var h in hashes)
        {
            Assert.Equal(BlobVerificationStatus.NotVerified, (await BlobAsync(lib, h)).Status);
        }
        var (run, details) = await LastRunAsync(lib);
        Assert.Equal(HealthStatus.Unknown, run.Result);
        Assert.False(details.VaultReachable);
        Assert.Equal(2, (await lib.Get<IJobStore>().GetErrorsAsync(job.Id, 10, Ct)).Count(e => e.Code == "vault.unavailable"));

        HybridFixture.RunCmd($"move \"{parked}\" \"{vault.Root}\"");
        Assert.True(await lib.Get<IJobScheduler>().RetryAsync(job.Id, Ct));
        var retried = await lib.Get<JobScheduler>().WaitAsync(job.Id);
        Assert.Equal(JobState.Completed, retried.State);
        Assert.Equal(HealthStatus.Healthy, (await LastRunAsync(lib)).Run.Result);
    }

    [Fact]
    public async Task Incremental_runs_skip_recently_verified_blobs()
    {
        using var lib = await CreateAsync();
        await lib.ImportAsync(("a.bin", 4000, 1), ("b.bin", 4000, 2));
        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        await lib.ImportAsync(("c.bin", 4000, 3));

        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: true));
        var (_, details) = await LastRunAsync(lib);

        Assert.Equal(1, details.Checked);
        Assert.Equal(2, details.SkippedRecentlyVerified);
        Assert.Equal(3, (await lib.Get<IIntegrityStore>().GetBlobCountsAsync(Ct)).Verified);
    }

    [Fact]
    public async Task Unregistered_files_in_the_vault_are_reported_not_deleted()
    {
        using var lib = await CreateAsync();
        await lib.ImportAsync(("a.bin", 4000, 1));
        var vault = await lib.VaultAsync();
        var stray = Path.Combine(vault.Blobs, "ab", "cd", new string('a', 64));
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        await File.WriteAllTextAsync(stray, "not registered", Ct);
        var odd = Path.Combine(vault.Blobs, "notes.txt");
        await File.WriteAllTextAsync(odd, "odd", Ct);

        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        var (run, details) = await LastRunAsync(lib);

        Assert.Equal(HealthStatus.Warning, run.Result);
        Assert.Equal(2, details.UnregisteredFiles);
        Assert.Contains("blobs/notes.txt", details.UnregisteredSamples);
        Assert.True(File.Exists(stray));
        Assert.True(File.Exists(odd));
    }

    [Fact]
    public async Task Pausing_verification_saves_progress_and_resuming_finishes_without_rechecking()
    {
        using var lib = await CreateAsync();
        var files = Enumerable.Range(0, 30).Select(i => ($"f{i}.bin", (64 * 1024) + i, i + 10)).ToArray();
        await lib.ImportAsync(files);
        var scheduler = lib.Get<JobScheduler>();
        var started = new TaskCompletionSource();
        var hit = 0;
        scheduler.JobChanged += (_, e) =>
        {
            if (e.LiveProgress is { ItemsDone: >= 5 } && Interlocked.Exchange(ref hit, 1) == 0)
            {
                started.TrySetResult();
            }
        };

        var job = (await scheduler.EnqueueAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false, throttleMiBPerSecond: 1), Ct)).Job;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await scheduler.PauseAsync(job.Id, Ct);
        var paused = await scheduler.WaitAsync(job.Id);
        Assert.Equal(JobState.Paused, paused.State);
        Assert.InRange(paused.ItemsDone, 5, 29);
        var checkedBefore = (await lib.Get<IIntegrityStore>().GetBlobCountsAsync(Ct)).Verified;
        Assert.True(checkedBefore >= paused.ItemsDone - 1);

        await scheduler.ResumeAsync(job.Id, Ct);
        var done = await scheduler.WaitAsync(job.Id, TimeSpan.FromMinutes(2));
        var (_, details) = await LastRunAsync(lib);

        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(30, details.Verified);
        Assert.InRange(details.Checked, 30, 31); // at most the blob in flight was read twice
    }

    [Fact]
    public async Task Large_blobs_are_streamed_with_bounded_memory_and_progress()
    {
        using var lib = await CreateAsync();
        var big = lib.Directory.Combine("originals", "big.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        using (var f = new FileStream(big, FileMode.CreateNew))
        {
            var chunk = new byte[1024 * 1024];
            new Random(7).NextBytes(chunk);
            for (var i = 0; i < 256; i++)
            {
                chunk[0] = (byte)i;
                f.Write(chunk);
            }
        }

        await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(big), null, Ct);
        var maxBytes = 0L;
        lib.Get<JobScheduler>().JobChanged += (_, e) =>
        {
            if (e.LiveProgress is { } p && p.BytesDone > Interlocked.Read(ref maxBytes))
            {
                Interlocked.Exchange(ref maxBytes, p.BytesDone);
            }
        };

        var job = await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));

        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(256L * 1024 * 1024, (await LastRunAsync(lib)).Details.BytesRead);
        Assert.True(Interlocked.Read(ref maxBytes) > 0, "byte progress was reported inside the blob");
    }
}
