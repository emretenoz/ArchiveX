using System.Diagnostics;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 19: duplicate clean-up through the Recycle Bin, preview-equals-result on synthetic batches of 10,000 files, execution as a
/// durable job (locks against scans, pause/resume, user-decision recovery) and a real cross-device move over the loopback share.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class FileOperationBatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task StoreHashesAsync(FileOperationSetup s, params string[] paths)
    {
        var hashes = new List<LocationHash>();
        foreach (var p in paths)
        {
            var item = await s.ItemAtAsync(p);
            var location = (await s.Library.Catalog.GetLocationsAsync(item.Id, Ct)).Single(l => string.Equals(l.Path, p, StringComparison.OrdinalIgnoreCase));
            hashes.Add(new LocationHash(location.Id, ContentHash.Parse(FileOperationSetup.Hash(p)), location.SizeBytes, location.LastWriteUtc, s.Library.Clock.UtcNow));
        }

        Assert.Equal(paths.Length, await s.Library.Get<IDuplicateCatalog>().SaveHashesAsync(hashes, Ct));
    }

    private static async Task<OperationTarget> CopyTargetAsync(FileOperationSetup s, string path)
    {
        var item = await s.ItemAtAsync(path);
        var location = (await s.Library.Catalog.GetLocationsAsync(item.Id, Ct)).Single(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase));
        return new OperationTarget(item.Id, location.Id);
    }

    // ------------------------------------------------------------------ duplicate clean-up

    [Fact]
    public async Task Duplicate_clean_up_rehashes_both_copies_recycles_the_extra_one_and_trashes_an_item_left_without_a_copy()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var keep = FileOperationSetup.Write(Path.Combine(s.A, "tatil.jpg"), 30_000, 61);
        var extra = Path.Combine(s.B, "tatil kopya.jpg");
        File.Copy(keep, extra);
        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(s.SourceB);
        await StoreHashesAsync(s, keep, extra);
        var extraItem = await s.ItemAtAsync(extra);

        var (plan, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Recycle, [await CopyTargetAsync(s, extra)]));

        Assert.Equal(OperationItemAction.Recycle, plan.Items[0].Action);
        Assert.Equal(keep, plan.Items[0].KeepPath);
        Assert.True(counts.IsCompleteSuccess, rows[0].Detail);
        Assert.False(File.Exists(extra));
        Assert.True(File.Exists(keep));
        Assert.Equal([extra], s.Fs.Recycled);
        var location = Assert.Single(await s.Library.Catalog.GetLocationsAsync(extraItem.Id, Ct));
        Assert.Equal(AvailabilityStatus.Deleted, location.Availability);
        Assert.NotNull((await s.Library.Catalog.GetItemAsync(extraItem.Id, Ct))!.TrashedUtc); // in ArchiveX Trash, restorable
        Assert.Equal(0, (await s.Library.Get<IDuplicateCatalog>().GetSummaryAsync(Ct)).Groups);
    }

    [Fact]
    public async Task The_last_copy_is_never_recycled_and_a_copy_that_changed_is_skipped()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 10_000, 62);
        var b = Path.Combine(s.B, "a.bin");
        File.Copy(a, b);
        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(s.SourceB);
        await StoreHashesAsync(s, a, b);

        // Both copies selected: neither may go (each would be the last one).
        var both = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Recycle, [await CopyTargetAsync(s, a), await CopyTargetAsync(s, b)]), Ct);
        Assert.All(both.Items, i => Assert.Equal(OperationIssue.LastCopy, i.Issue));
        await s.Service.DiscardAsync(both.Id, Ct);

        // The copy that would stay changes after the preview: re-hashing at execution time stops the removal.
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Recycle, [await CopyTargetAsync(s, b)]), Ct);
        Assert.Equal(OperationItemAction.Recycle, plan.Items[0].Action);
        var bytes = File.ReadAllBytes(a);
        bytes[0] ^= 1;
        File.WriteAllBytes(a, bytes);
        await s.Store.ApproveAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        OperationAssert.Outcome((await s.AllRowsAsync(plan.Id))[0], OperationItemOutcome.Skipped, OperationIssue.NoAvailableCopy);
        Assert.True(File.Exists(b));
        Assert.Equal(0, s.Fs.Recycles);
    }

    [Fact]
    public async Task A_vault_copy_counts_as_the_surviving_copy_and_vault_blobs_are_never_recycled()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 20_000, 63);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(a);
        await s.Library.Get<Application.Storage.IManagedImporter>().ImportAsync(new Application.Storage.ImportRequest(a) { AttachToItemId = item.Id }, null, Ct);
        await StoreHashesAsync(s, a);
        var locations = await s.Library.Catalog.GetLocationsAsync(item.Id, Ct);
        var managed = locations.Single(l => l.Kind == StorageKind.Managed);

        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Recycle,
            [await CopyTargetAsync(s, a), new OperationTarget(item.Id, managed.Id)]), Ct);

        Assert.Equal(OperationItemAction.Recycle, plan.Items[0].Action);
        Assert.Contains(Path.DirectorySeparatorChar + "blobs" + Path.DirectorySeparatorChar, plan.Items[0].KeepPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OperationIssue.NotReferenced, plan.Items[1].Issue);
        await s.Store.ApproveAsync(plan.Id, Ct);
        Assert.Equal(1, (await s.Executor.RunAsync(plan.Id, null, null, Ct)).Succeeded);
        Assert.Null((await s.Library.Catalog.GetItemAsync(item.Id, Ct))!.TrashedUtc); // the vault copy remains: not trashed
    }

    // ------------------------------------------------------------------ preview equals result, 10,000 files

    /// <summary>Shared by the two 10,000-file classes below (separate classes so xUnit runs them in parallel).</summary>
    internal static async Task PreviewEqualsResultAsync(FileOperationKind kind, ConflictPolicy policy)
    {
        // The acceptance size is 10,000 (ARCHIVEX_STRESS=1, recorded in PROGRESS for Phase 19). The default suite runs the identical
        // check on 1,000 files: at 10,000 the two runs saturate the disk for about two minutes and make unrelated timing tests in the
        // parallel assemblies (PDF preview latency) fail.
        var Count = Performance.Bench.Stress ? 10_000 : 1_000;
        var setupClock = Stopwatch.StartNew();
        using var s = await FileOperationSetup.CreateAsync();
        var sources = new List<string>(Count);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < Count; i++)
        {
            // 40 folders; every 25th name repeats across folders (a conflict inside the batch); every 50th exists at the destination.
            var name = i % 25 == 0 ? $"ortak-{i / 200}.txt" : $"dosya-{i:D5}-ğüş.txt";
            var path = Path.Combine(s.A, $"klasör-{i % 40:D2}", name);
            if (File.Exists(path))
            {
                name = $"dosya-{i:D5}-ğüş.txt";
                path = Path.Combine(s.A, $"klasör-{i % 40:D2}", name);
            }

            File.WriteAllText(path.EnsureFolder(), $"içerik {i}");
            sources.Add(path);
            if (i % 50 == 1)
            {
                File.WriteAllText(Path.Combine(kind == FileOperationKind.Move ? s.B : s.Outside, name), "var olan");
            }
        }

        await s.ScanAsync(s.SourceA);
        foreach (var p in sources)
        {
            hashes[p] = FileOperationSetup.Hash(p);
        }

        var destination = kind == FileOperationKind.Move ? s.B : s.Outside;
        var existing = FileLinks.Fingerprint(destination);
        var targets = new List<OperationTarget>(Count);
        foreach (var p in sources)
        {
            targets.Add(new OperationTarget((await s.ItemAtAsync(p)).Id));
        }

        var setupTime = setupClock.Elapsed;
        var clock = Stopwatch.StartNew();
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, targets) { Destination = destination, Policy = policy }, Ct);
        var planTime = clock.Elapsed;
        Assert.Equal(Count, plan.Items.Count);
        Assert.Contains(plan.Items, i => i.Issue is OperationIssue.DuplicateTargetInBatch or OperationIssue.DestinationExists || i.Renamed);
        await s.Store.ApproveAsync(plan.Id, Ct);
        clock.Restart();
        var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var runTime = clock.Elapsed;
        var rows = await s.AllRowsAsync(plan.Id);

        Assert.Equal(0, counts.Unfinished);
        var created = 0;
        for (var i = 0; i < Count; i++)
        {
            var planned = plan.Items[i];
            var row = rows[i];
            Assert.Equal(planned.Seq, row.Seq);
            Assert.Equal(planned.Action, row.Action);
            Assert.Equal(planned.DestinationPath, row.DestinationPath);
            if (planned.Action == OperationItemAction.Skip)
            {
                OperationAssert.Outcome(row, OperationItemOutcome.Skipped, planned.Issue);
                Assert.True(File.Exists(sources[i]));
                continue;
            }

            OperationAssert.Outcome(row, OperationItemOutcome.Succeeded);
            Assert.Equal(hashes[sources[i]], FileOperationSetup.Hash(planned.DestinationPath!));
            Assert.Equal(kind == FileOperationKind.Copy, File.Exists(sources[i]));
            created++;
        }

        // Nothing else appeared at the destination, and nothing that was there changed.
        var after = FileLinks.Fingerprint(destination);
        Assert.Equal(existing.Count + created, after.Count);
        Assert.All(existing, e => Assert.Equal(e.Value, after[e.Key]));
        FileOperationSetup.AssertNoStaging(s.Library.Directory.Path);
        if (kind == FileOperationKind.Move)
        {
            await s.ScanAsync(s.SourceA);
            await s.ScanAsync(s.SourceB);
            // Every moved or skipped file is one item (no duplicates, no losses); the files that already were in B are new items.
            Assert.Equal(Count + existing.Count, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"TIMING {kind}/{policy}: setup {setupTime.TotalSeconds:F1} s, plan {planTime.TotalSeconds:F1} s, run {runTime.TotalSeconds:F1} s, {created} files changed, {Count - created} skipped as previewed");
    }

    // ------------------------------------------------------------------ as a durable job

    [Fact]
    public async Task An_approved_plan_runs_as_a_job_that_excludes_scans_of_its_folders_and_waits_for_the_user_after_a_crash()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(0, 4).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"f{i}.bin"), 1000, 70 + i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var scheduler = s.Library.Get<JobScheduler>();
        await scheduler.StartAsync(Ct);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(files)) { Destination = s.B }, Ct);
        var handler = s.Library.Get<IEnumerable<IJobHandler>>().Single(h => h.Kind == JobKind.FileOperation);
        Assert.Equal(ResumePolicy.UserDecision, handler.Traits.Resume);

        var jobId = await s.Service.ApproveAsync(plan.Id, Ct);
        var job = await s.Library.Get<IJobStore>().GetAsync(jobId, Ct);
        Assert.Contains(JobLocks.Source(s.SourceA.Id), handler.GetLockKeys(job!));
        Assert.Contains(JobLocks.Source(s.SourceB.Id), handler.GetLockKeys(job!));
        var final = await scheduler.WaitAsync(jobId);
        Assert.Equal(JobState.Completed, final.State);
        Assert.All(files, f => Assert.True(File.Exists(Path.Combine(s.B, Path.GetFileName(f)))));
        Assert.Equal(FileOperationState.Finished, (await s.Service.GetAsync(plan.Id, Ct))!.State);
        Assert.False(await s.Service.RollBackAsync(plan.Id, Ct)); // a finished operation is not rolled back (undo is Phase 20)
        await scheduler.StopAsync(Ct);
    }

    // ------------------------------------------------------------------ a real cross-device move

    [Fact]
    public async Task A_move_to_a_folder_reached_through_the_loopback_share_is_a_verified_copy_not_a_rename()
    {
        using var s = await FileOperationSetup.CreateAsync();
        Directory.CreateDirectory(s.Library.Directory.Combine("C"));
        var share = LoopbackShare.ToUnc(s.Library.Directory.Combine("C"));
        Assert.SkipWhen(share is null, LoopbackShare.SkipReason);
        s.Fs.ExtraRoots.Add(share!);
        var network = await s.Sources.RegisterAsync(share!, "Ağ", Ct);
        var a = FileOperationSetup.Write(Path.Combine(s.A, "rapor.docx"), 1024 * 1024 + 9, 80);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(a);

        var (plan, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = share });

        // Same disk, but Windows names it as another volume (\\localhost\C$\): one rename could not move it, so ArchiveX copies,
        // verifies through the SMB redirector, then recycles the original.
        Assert.Equal(OperationItemAction.CopyThenRecycle, plan.Items[0].Action);
        Assert.True(counts.IsCompleteSuccess, rows[0].Detail);
        Assert.Equal(hash, FileOperationSetup.Hash(Path.Combine(share!, "rapor.docx")));
        Assert.False(File.Exists(a));
        Assert.Equal(network.Id, (await s.Library.Catalog.GetLocationsAsync((await s.ItemAtAsync(Path.Combine(share!, "rapor.docx"))).Id, Ct)).Single().SourceId);
    }
}

/// <summary>Acceptance: the preview matches the executed result for a synthetic batch of 10,000 files (copy, Keep both; 1,000 by default, 10,000 with ARCHIVEX_STRESS=1).</summary>
[Collection(FileOperationTestGroup.Name)]
public class PreviewEqualsResultCopyTests
{
    [Fact]
    public Task The_preview_matches_the_executed_result_for_synthetic_copy_batches() =>
        FileOperationBatchTests.PreviewEqualsResultAsync(FileOperationKind.Copy, ConflictPolicy.KeepBoth);
}

/// <summary>Acceptance: the preview matches the executed result for a synthetic batch of 10,000 files (same-volume move, Skip; 1,000 by default, 10,000 with ARCHIVEX_STRESS=1).</summary>
[Collection(FileOperationTestGroup.Name)]
public class PreviewEqualsResultMoveTests
{
    [Fact]
    public Task The_preview_matches_the_executed_result_for_synthetic_move_batches() =>
        FileOperationBatchTests.PreviewEqualsResultAsync(FileOperationKind.Move, ConflictPolicy.Skip);
}

internal static class PathTestExtensions
{
    public static string EnsureFolder(this string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }
}
