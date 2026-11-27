using System.Diagnostics;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Storage.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 19 acceptance: termination at any step of a cross-volume move leaves the source intact or a verified destination (never
/// neither); an interrupted operation resumes or compensates according to its journal; a source is removed only after a matching
/// SHA-256 at the destination; permission, disk-full and offline errors are reported per item without aborting unrelated items.
/// "Crash" here is an exception thrown from the executor's hook at a durable point (the process state after it is what a kill
/// leaves, except that in-flight finally blocks ran); real process kills are in <see cref="FileOperationProcessKillTests"/>.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class FileOperationRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SimulatedCrash : Exception
    {
    }

    private static async Task<(FileOperationSetup S, string Source, string Dest, string Hash, Guid Op)> CrashedMoveAsync(string point, bool crossVolume = true)
    {
        var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = crossVolume });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "belge.pdf"), 2 * 1024 * 1024 + 5, 21);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Hook = (_, _, p) =>
        {
            if (p == point)
            {
                throw new SimulatedCrash();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();
        return (s, source, Path.Combine(s.B, "belge.pdf"), hash, plan.Id);
    }

    [Theory]
    [InlineData("copying")]
    [InlineData("prepared")]
    [InlineData("committed")]
    [InlineData("source-removed")]
    public async Task A_crash_at_any_step_of_a_cross_volume_move_never_loses_both_and_resume_completes_it(string point)
    {
        var (s, source, dest, hash, op) = await CrashedMoveAsync(point);
        using (s)
        {
            OperationAssert.SourceOrVerifiedDestination(source, dest, hash, s.Fs);
            Assert.Equal(point == "source-removed" ? 1 : 0, s.Fs.Recycles);

            var counts = await s.Executor.RunAsync(op, null, null, Ct);

            Assert.True(counts.IsCompleteSuccess);
            Assert.False(File.Exists(source));
            Assert.Equal(hash, FileOperationSetup.Hash(dest));
            Assert.Equal(1, s.Fs.Recycles); // never recycled twice
            var item = await s.ItemAtAsync(dest);
            Assert.Single(await s.Library.Catalog.GetLocationsAsync(item.Id, Ct));
            FileOperationSetup.AssertNoStaging(s.Library.Directory.Path);

            // Recovery is idempotent: running the finished operation again changes nothing.
            var before = FileLinks.Fingerprint(s.B);
            Assert.True((await s.Executor.RunAsync(op, null, null, Ct)).IsCompleteSuccess);
            Assert.Equal(before, FileLinks.Fingerprint(s.B));
            Assert.Equal(1, s.Fs.Recycles);
        }
    }

    [Theory]
    [InlineData("copying", OperationItemOutcome.NotStarted)]
    [InlineData("prepared", OperationItemOutcome.RolledBack)]
    [InlineData("committed", OperationItemOutcome.RolledBack)]
    [InlineData("source-removed", OperationItemOutcome.Succeeded)] // the source is in the Recycle Bin: finished forward, never neither
    public async Task Roll_back_after_a_crash_restores_the_state_before_the_move_where_that_is_safe(string point, OperationItemOutcome expected)
    {
        var (s, source, dest, hash, op) = await CrashedMoveAsync(point);
        using (s)
        {
            Assert.True(await s.Store.RequestRollbackAsync(op, Ct));
            var counts = await s.Executor.RunAsync(op, null, null, Ct);

            var row = (await s.AllRowsAsync(op))[0];
            Assert.Equal(expected, row.Outcome);
            Assert.Equal(0, counts.Unfinished);
            OperationAssert.SourceOrVerifiedDestination(source, dest, hash, s.Fs);
            if (expected == OperationItemOutcome.Succeeded)
            {
                Assert.Equal(hash, FileOperationSetup.Hash(dest));
                Assert.NotNull(await s.Library.Catalog.FindByPathAsync(dest, Ct));
            }
            else
            {
                Assert.Equal(hash, FileOperationSetup.Hash(source));
                Assert.False(File.Exists(dest));
                Assert.NotNull(await s.Library.Catalog.FindByPathAsync(source, Ct));
            }

            FileOperationSetup.AssertNoStaging(s.Library.Directory.Path);
        }
    }

    [Theory]
    [InlineData("prepared", OperationItemOutcome.NotStarted)]
    [InlineData("source-removed", OperationItemOutcome.RolledBack)]
    public async Task A_rename_crash_resumes_or_is_renamed_back(string point, OperationItemOutcome rollbackOutcome)
    {
        var (s, source, dest, hash, op) = await CrashedMoveAsync(point, crossVolume: false);
        using (s)
        {
            Assert.True(File.Exists(source) ^ File.Exists(dest));
            Assert.Equal(0, s.Fs.Recycles);
            Assert.True(await s.Store.RequestRollbackAsync(op, Ct));
            await s.Executor.RunAsync(op, null, null, Ct);
            Assert.Equal(rollbackOutcome, (await s.AllRowsAsync(op))[0].Outcome);
            Assert.True(File.Exists(source));
            Assert.False(File.Exists(dest));
            Assert.Equal(hash, FileOperationSetup.Hash(source));
        }

        var (s2, source2, dest2, hash2, op2) = await CrashedMoveAsync(point, crossVolume: false);
        using (s2)
        {
            Assert.True((await s2.Executor.RunAsync(op2, null, null, Ct)).IsCompleteSuccess);
            Assert.False(File.Exists(source2));
            Assert.Equal(hash2, FileOperationSetup.Hash(dest2));
            Assert.NotNull(await s2.Library.Catalog.FindByPathAsync(dest2, Ct));
        }
    }

    [Fact]
    public async Task An_interrupted_recovery_is_itself_recoverable()
    {
        var (s, source, dest, hash, op) = await CrashedMoveAsync("committed");
        using (s)
        {
            s.Hook = (_, _, p) =>
            {
                if (p == "source-removed")
                {
                    throw new SimulatedCrash();
                }
            };
            await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(op, null, null, Ct));
            s.Hook = null;
            OperationAssert.SourceOrVerifiedDestination(source, dest, hash, s.Fs);
            await s.RestartAsync();
            Assert.True((await s.Executor.RunAsync(op, null, null, Ct)).IsCompleteSuccess);
            Assert.Equal(1, s.Fs.Recycles);
            Assert.Equal(hash, FileOperationSetup.Hash(dest));
        }
    }

    // ------------------------------------------------------------------ verification before any removal

    [Fact]
    public async Task A_copy_that_does_not_verify_is_discarded_and_the_source_is_never_removed()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 3 * 1024 * 1024, 31);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        s.Fs.WrapStaging = (_, stream) => new FaultStream(stream, corruptAt: 1_500_000); // the disk "wrote" one wrong byte

        var (_, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B });

        OperationAssert.Outcome(rows[0], OperationItemOutcome.Failed, OperationIssue.VerificationFailed);
        Assert.Equal(hash, FileOperationSetup.Hash(source));
        Assert.False(File.Exists(Path.Combine(s.B, "a.bin")));
        Assert.Equal(0, s.Fs.Recycles);
        FileOperationSetup.AssertNoStaging(s.Library.Directory.Path);
    }

    [Fact]
    public async Task A_destination_modified_after_it_was_verified_blocks_the_row_and_keeps_the_source()
    {
        var (s, source, dest, hash, op) = await CrashedMoveAsync("committed");
        using (s)
        {
            var bytes = File.ReadAllBytes(dest);
            bytes[100] ^= 0x55; // another program changed the copy, same size
            File.WriteAllBytes(dest, bytes);
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source));

            await s.Executor.RunAsync(op, null, null, Ct);

            OperationAssert.Outcome((await s.AllRowsAsync(op))[0], OperationItemOutcome.Blocked, OperationIssue.DestinationChanged);
            Assert.Equal(hash, FileOperationSetup.Hash(source));
            Assert.Equal(0, s.Fs.Recycles);
            Assert.True(File.Exists(dest)); // not deleted either: it is someone else's change
        }
    }

    [Fact]
    public async Task A_database_failure_after_the_file_moved_is_recovered_by_resuming()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 50_000, 41);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var store = s.Library.Get<SqliteFileOperationStore>();
        store.BeforeFinishCommit = (_, _) => throw new DatabaseFullException("injected: the library drive is full", new IOException());
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);

        await Assert.ThrowsAsync<DatabaseFullException>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        var dest = Path.Combine(s.B, "a.bin");
        Assert.Equal(hash, FileOperationSetup.Hash(dest));
        Assert.False(File.Exists(source)); // the file moved; the catalog transaction rolled back
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Assert.Equal(OperationItemStep.SourceRemoved, row.Step);
        Assert.Equal(OperationItemOutcome.None, row.Outcome); // never reported done while the catalog says otherwise
        Assert.NotNull(await s.Library.Catalog.FindByPathAsync(source, Ct));

        store.BeforeFinishCommit = null;
        Assert.True((await s.Executor.RunAsync(plan.Id, null, null, Ct)).IsCompleteSuccess);
        Assert.NotNull(await s.Library.Catalog.FindByPathAsync(dest, Ct));
        Assert.Null(await s.Library.Catalog.FindByPathAsync(source, Ct));
        Assert.Equal(1, s.Fs.Recycles);
    }

    [Fact]
    public async Task Cancellation_mid_copy_removes_the_staging_file_and_resume_finishes_the_batch()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(0, 3).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"f{i}.bin"), 4 * 1024 * 1024, 50 + i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(files)) { Destination = s.Outside }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        using var cts = new CancellationTokenSource();
        s.Hook = (_, seq, p) =>
        {
            if (seq == 1 && p == "copying")
            {
                cts.Cancel();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Executor.RunAsync(plan.Id, null, null, cts.Token));
        s.Hook = null;
        // The three files form one commit group: nothing of it was committed, so every row is still Pending (not started), and the
        // verified staging copy of the first file was discarded with the half-written one of the second.
        var rows = await s.AllRowsAsync(plan.Id);
        Assert.All(rows, r => Assert.Equal((OperationItemOutcome.None, OperationItemStep.Pending), (r.Outcome, r.Step)));
        FileOperationSetup.AssertNoStaging(s.Outside); // an unverified copy never stays behind
        Assert.Empty(Directory.EnumerateFiles(s.Outside));

        Assert.True((await s.Executor.RunAsync(plan.Id, null, null, Ct)).IsCompleteSuccess);
        Assert.All(files, f => Assert.Equal(FileOperationSetup.Hash(f), FileOperationSetup.Hash(Path.Combine(s.Outside, Path.GetFileName(f)))));
    }

    // ------------------------------------------------------------------ per-item errors

    [Fact]
    public async Task Permission_disk_full_lock_and_offline_errors_are_reported_per_item_and_the_rest_completes()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var offlineFolder = s.Library.Directory.Combine("Removable");
        Directory.CreateDirectory(offlineFolder);
        using var drive = SubstDrive.Create(offlineFolder);
        Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no drive letter");
        s.Fs.ExtraRoots.Add(drive!.Root);
        var removable = await s.Sources.RegisterAsync(drive.Root, "USB", Ct);

        var ok1 = FileOperationSetup.Write(Path.Combine(s.A, "1-ok.txt"), 1000, 1);
        var denied = FileOperationSetup.Write(Path.Combine(s.A, "2-denied.txt"), 1000, 2);
        var full = FileOperationSetup.Write(Path.Combine(s.A, "3-full.txt"), 3 * 1024 * 1024, 3);
        var locked = FileOperationSetup.Write(Path.Combine(s.A, "4-locked.txt"), 1000, 4);
        var offline = FileOperationSetup.Write(Path.Combine(drive.Root, "5-offline.txt"), 1000, 5);
        var ok2 = FileOperationSetup.Write(Path.Combine(s.A, "6-ok.txt"), 1000, 6);
        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(removable);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(ok1, denied, full, locked, offline, ok2)) { Destination = s.Outside }, Ct);
        Assert.All(plan.Items, i => Assert.Equal(OperationItemAction.Copy, i.Action));
        await s.Store.ApproveAsync(plan.Id, Ct);

        // Real Windows conditions where possible: an ACL that denies reading the data, an exclusive lock held by "another program",
        // a drive letter that disappears. Disk full is injected (a real full disk is never provoked on this machine).
        RunIcacls(denied, "/deny", "*S-1-1-0:(RD)");
        using var holder = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var fullStaging = FileOperationExecutor.StagingNameOf(plan.Id, 2);
        s.Fs.WrapStaging = (path, stream) => Path.GetFileName(path) == fullStaging ? new FaultStream(stream, failAfter: 1024 * 1024) : stream;
        drive.Remove();
        try
        {
            var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);
            var rows = await s.AllRowsAsync(plan.Id);
            OperationAssert.Outcome(rows[0], OperationItemOutcome.Succeeded);
            OperationAssert.Outcome(rows[1], OperationItemOutcome.Failed, OperationIssue.AccessDenied);
            OperationAssert.Outcome(rows[2], OperationItemOutcome.Failed, OperationIssue.DiskFull);
            OperationAssert.Outcome(rows[3], OperationItemOutcome.Failed, OperationIssue.Locked);
            OperationAssert.Outcome(rows[4], OperationItemOutcome.Failed, OperationIssue.SourceOffline);
            OperationAssert.Outcome(rows[5], OperationItemOutcome.Succeeded);
            Assert.Equal((2, 4, 0), (counts.Succeeded, counts.Failed, counts.Unfinished));
            Assert.False(counts.IsCompleteSuccess); // a partly completed batch is never reported as a success
            FileOperationSetup.AssertNoStaging(s.Outside);
            Assert.Equal(["1-ok.txt", "6-ok.txt"], Directory.GetFiles(s.Outside).Select(Path.GetFileName).Order());
            var activity = await s.Library.Get<Application.Activity.IActivityLog>().QueryAsync(new Application.Activity.ActivityQuery(), Ct);
            Assert.Contains(activity.Entries, a => a.Kind == "fileop.finished" && a.Result == Domain.Jobs.ActivityResult.Warning);
        }
        finally
        {
            RunIcacls(denied, "/reset");
        }
    }

    [Fact]
    public async Task Free_space_is_checked_when_planning_and_again_before_each_copy()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var small = FileOperationSetup.Write(Path.Combine(s.A, "küçük.bin"), 1000, 91);
        var large = FileOperationSetup.Write(Path.Combine(s.A, "büyük.bin"), 2 * 1024 * 1024, 92);
        await s.ScanAsync(s.SourceA);

        // Planning: the second file does not fit next to the first plus the 64 MiB margin.
        s.Fs.FreeBytes = s.Options.FreeSpaceMargin + 1_500_000;
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(small, large)) { Destination = s.Outside }, Ct);
        Assert.Equal([OperationIssue.None, OperationIssue.InsufficientSpace], plan.Items.Select(i => i.Issue));
        Assert.Equal(OperationItemAction.Skip, plan.Items[1].Action);
        await s.Service.DiscardAsync(plan.Id, Ct);

        // Execution: enough space at planning, the drive filled up before the copy ran.
        s.Fs.FreeBytes = null;
        plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(large)) { Destination = s.Outside }, Ct);
        Assert.Equal(OperationItemAction.Copy, plan.Items[0].Action);
        s.Fs.FreeBytes = 1024;
        await s.Store.ApproveAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        OperationAssert.Outcome((await s.AllRowsAsync(plan.Id))[0], OperationItemOutcome.Failed, OperationIssue.InsufficientSpace);
        Assert.Empty(Directory.EnumerateFiles(s.Outside, "*", new EnumerationOptions { AttributesToSkip = 0 }));
    }

    [Fact]
    public async Task A_disconnected_source_is_offline_never_missing_and_nothing_else_is_touched()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var folder = s.Library.Directory.Combine("Removable");
        Directory.CreateDirectory(folder);
        using var drive = SubstDrive.Create(folder);
        Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no drive letter");
        s.Fs.ExtraRoots.Add(drive!.Root);
        var removable = await s.Sources.RegisterAsync(drive.Root, "USB", Ct);
        var file = FileOperationSetup.Write(Path.Combine(drive.Root, "foto.jpg"), 1000, 7);
        await s.ScanAsync(removable);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(file)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        drive.Remove();

        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        OperationAssert.Outcome((await s.AllRowsAsync(plan.Id))[0], OperationItemOutcome.Failed, OperationIssue.SourceOffline);
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.B));
        Assert.True(File.Exists(Path.Combine(folder, "foto.jpg"))); // the file itself is fine on the "unplugged" drive
        Assert.Equal(0, s.Fs.Recycles);
    }

    private static void RunIcacls(string path, params string[] args)
    {
        Assert.StartsWith(Path.Combine(Path.GetTempPath(), "ArchiveX.Tests"), path, StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo("icacls.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(path);
        foreach (var a in args)
        {
            start.ArgumentList.Add(a);
        }

        using var p = Process.Start(start)!;
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd());
    }
}
