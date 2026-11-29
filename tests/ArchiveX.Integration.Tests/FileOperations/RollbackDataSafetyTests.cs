using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Storage.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Check #2 final re-audit, RA-02 (docs/audits/CHECK_2_FINAL_REAUDIT.md §5): ArchiveX must never delete one of its own verified copies
/// (a staging file or a committed copy) unless another valid copy is proven to exist — the original at its place, unchanged, with the
/// verified SHA-256. Every test here crashes the job at a durable point, changes the original the way a user or another program can,
/// then rolls back or resumes, and checks file <b>contents</b> by hash, not outcomes.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class RollbackDataSafetyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private sealed class SimulatedCrash : Exception
    {
    }

    public enum Original
    {
        /// <summary>Untouched: the only case in which roll-back may remove ArchiveX's copy.</summary>
        Intact,

        /// <summary>Deleted (by the user or another program) after the crash.</summary>
        Gone,

        /// <summary>Rewritten in place with its size and write time restored: only a re-hash can tell.</summary>
        RewrittenSameStamp,

        /// <summary>Edited (different size).</summary>
        Edited,
    }

    private static readonly EnumerationOptions All = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    /// <summary>Files below <paramref name="root"/> with this content, staging files excluded (a copy the user can find).</summary>
    private static List<string> VisibleCopies(string root, string hash) =>
        Directory.GetFiles(root, "*", All).Where(f => !Path.GetFileName(f).StartsWith(".axop-", StringComparison.Ordinal) && FileOperationSetup.Hash(f) == hash).ToList();

    /// <summary>Files below <paramref name="root"/> with this content, staging files included.</summary>
    private static List<string> AnyCopies(string root, string hash) =>
        Directory.GetFiles(root, "*", All).Where(f => !f.Contains("$simulated-recycle-bin", StringComparison.Ordinal) && FileOperationSetup.Hash(f) == hash).ToList();

    private static string ChangeOriginal(string source, Original how, int seed)
    {
        switch (how)
        {
            case Original.Gone:
                File.Delete(source);
                return "";
            case Original.RewrittenSameStamp:
            {
                var write = File.GetLastWriteTimeUtc(source);
                var size = (int)new FileInfo(source).Length;
                var data = new byte[size];
                new Random(seed + 1000).NextBytes(data);
                using (var f = new FileStream(source, FileMode.Open, FileAccess.Write))
                {
                    f.Write(data);
                }

                File.SetLastWriteTimeUtc(source, write);
                return FileOperationSetup.Hash(source);
            }

            case Original.Edited:
                File.AppendAllText(source, "edited");
                return FileOperationSetup.Hash(source);
            default:
                return FileOperationSetup.Hash(source);
        }
    }

    /// <summary>Plans and approves a copy or (cross-volume) move of one file, then crashes it at <paramref name="point"/> and restarts.</summary>
    private static async Task<(Guid Plan, string Source, string Hash)> CrashAsync(FileOperationSetup s, FileOperationKind kind, string point, string name, int seed)
    {
        var source = FileOperationSetup.Write(Path.Combine(s.A, name), 300_000, seed);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        var store = (ArchiveX.Infrastructure.Catalog.SqliteFileOperationStore)s.Store;
        if (point == "finish")
        {
            store.BeforeFinishCommit = (_, _) => throw new SimulatedCrash();
        }
        else
        {
            s.Hook = (_, _, p) =>
            {
                if (p == point)
                {
                    throw new SimulatedCrash();
                }
            };
        }

        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        store.BeforeFinishCommit = null;
        s.Hook = null;
        await s.RestartAsync();
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Log($"after crash at {point}: step {row.Step}; files in B: {string.Join(", ", Directory.GetFiles(s.B, "*", All).Select(Path.GetFileName))}");
        return (plan.Id, source, hash);
    }

    private static async Task RollBackAsync(FileOperationSetup s, Guid plan)
    {
        Assert.True(await s.Store.RequestRollbackAsync(plan, Ct));
        await s.Executor.RunAsync(plan, null, null, Ct);
    }

    // RA-02 core: roll back after a crash at every durable point of a copy and a cross-volume move, with the original intact, gone or
    // changed. The content that existed before the roll-back must exist after it — the original's current content always, and the
    // verified copy's content whenever the original no longer holds it. The roll-back is then repeated and a resume attempted.
    [Theory]
    [InlineData(FileOperationKind.Copy, "prepared", Original.Intact)]
    [InlineData(FileOperationKind.Copy, "prepared", Original.Gone)]
    [InlineData(FileOperationKind.Copy, "prepared", Original.RewrittenSameStamp)]
    [InlineData(FileOperationKind.Copy, "prepared", Original.Edited)]
    [InlineData(FileOperationKind.Copy, "finish", Original.Intact)]
    [InlineData(FileOperationKind.Copy, "finish", Original.Gone)]
    [InlineData(FileOperationKind.Copy, "finish", Original.RewrittenSameStamp)]
    [InlineData(FileOperationKind.Move, "prepared", Original.Intact)]
    [InlineData(FileOperationKind.Move, "prepared", Original.Gone)]
    [InlineData(FileOperationKind.Move, "prepared", Original.RewrittenSameStamp)]
    [InlineData(FileOperationKind.Move, "prepared", Original.Edited)]
    [InlineData(FileOperationKind.Move, "committed", Original.Intact)]
    [InlineData(FileOperationKind.Move, "committed", Original.Gone)]
    [InlineData(FileOperationKind.Move, "committed", Original.RewrittenSameStamp)]
    [InlineData(FileOperationKind.Move, "committed", Original.Edited)]
    public async Task Roll_back_after_a_crash_never_loses_content(FileOperationKind kind, string point, Original how)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, copied) = await CrashAsync(s, kind, point, "tek.pdf", 31);
        var current = ChangeOriginal(source, how, 31);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            if (attempt == 1)
            {
                await RollBackAsync(s, plan);
            }
            else
            {
                // Repeated roll-back and resume of a finished operation: refused or a no-op, never a second deletion.
                await s.Store.RequestRollbackAsync(plan, Ct);
                await s.Executor.RunAsync(plan, null, null, Ct);
                await s.Service.ResumeAsync(plan, Ct);
                await s.RestartAsync();
            }

            var row = (await s.AllRowsAsync(plan))[0];
            var inB = VisibleCopies(s.B, copied);
            Log($"attempt {attempt}: {row.Outcome}/{row.OutcomeIssue} step {row.Step}: {row.Detail}; copies of the copied content in B: {inB.Count}; " +
                $"source exists {File.Exists(source)}; staging left {Directory.GetFiles(s.B, ".axop-*", All).Length}");
            Assert.NotEqual(OperationItemOutcome.None, row.Outcome);

            if (how == Original.Intact)
            {
                // The one case where undoing is safe: the original is proven, the copy is removed, the folder is as before.
                Assert.Equal(copied, FileOperationSetup.Hash(source));
                Assert.Empty(inB);
                Assert.Equal(OperationItemOutcome.RolledBack, row.Outcome);
            }
            else
            {
                Assert.True(inB.Count == 1, "Roll back deleted the only remaining copy of the content that was copied.");
                if (how != Original.Gone)
                {
                    Assert.Equal(current, FileOperationSetup.Hash(source)); // the changed original is never touched
                }

                Assert.NotEqual(OperationItemOutcome.RolledBack, row.Outcome); // the report must not claim the copy was undone
            }

            FileOperationSetup.AssertNoStaging(s.B);
        }
    }

    // A crash inside the roll-back itself, right after the kept copy got its final name: running the roll-back again keeps it.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task A_crash_during_roll_back_never_loses_content(FileOperationKind kind)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, copied) = await CrashAsync(s, kind, "prepared", "yarim.pdf", 32);
        File.Delete(source);
        Assert.True(await s.Store.RequestRollbackAsync(plan, Ct));
        s.Hook = (_, _, p) =>
        {
            if (p == "kept")
            {
                throw new SimulatedCrash();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();
        Assert.Single(AnyCopies(s.B, copied));

        await s.Executor.RunAsync(plan, null, null, Ct);
        var row = (await s.AllRowsAsync(plan))[0];
        Log($"after the second roll-back: {row.Outcome}/{row.OutcomeIssue}: {row.Detail}");
        Assert.Single(VisibleCopies(s.B, copied));
        Assert.NotEqual(OperationItemOutcome.None, row.Outcome);
        Assert.NotEqual(OperationItemOutcome.RolledBack, row.Outcome);
    }

    // Resume at Prepared (re-audit, related paths): another file took the destination name while the original disappeared. The verified
    // staging copy is the only copy of the content; it is committed under a free name, and the other file is untouched.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task Resume_at_prepared_with_a_foreign_file_at_the_destination_keeps_the_only_copy(FileOperationKind kind)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, copied) = await CrashAsync(s, kind, "prepared", "rapor.pdf", 33);
        var foreign = FileOperationSetup.Write(Path.Combine(s.B, "rapor.pdf"), 1_000, 99);
        var foreignHash = FileOperationSetup.Hash(foreign);
        File.Delete(source);

        await s.Executor.RunAsync(plan, null, null, Ct);
        var row = (await s.AllRowsAsync(plan))[0];
        var kept = VisibleCopies(s.B, copied);
        Log($"after resume: {row.Outcome}/{row.OutcomeIssue}: {row.Detail}; kept as {string.Join(", ", kept.Select(Path.GetFileName))}");
        Assert.Equal(foreignHash, FileOperationSetup.Hash(foreign));
        Assert.Single(kept);
        Assert.NotEqual(foreign, kept[0]);
        FileOperationSetup.AssertNoStaging(s.B);
    }

    // Same, with the original intact: the old behaviour (skip, "destination exists", staging discarded) stays, because the original is
    // a proven copy.
    [Fact]
    public async Task Resume_at_prepared_with_a_foreign_file_and_the_original_intact_skips_and_discards_staging()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, copied) = await CrashAsync(s, FileOperationKind.Copy, "prepared", "rapor.pdf", 34);
        FileOperationSetup.Write(Path.Combine(s.B, "rapor.pdf"), 1_000, 98);

        await s.Executor.RunAsync(plan, null, null, Ct);
        var row = (await s.AllRowsAsync(plan))[0];
        OperationAssert.Outcome(row, OperationItemOutcome.Skipped, OperationIssue.DestinationExists);
        Assert.Equal(copied, FileOperationSetup.Hash(source));
        Assert.Empty(VisibleCopies(s.B, copied));
        FileOperationSetup.AssertNoStaging(s.B);
    }

    // Resume at Prepared: the commit rename fails with an I/O error while the original is gone. The staging copy must not be deleted.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task Resume_at_prepared_with_a_failing_commit_keeps_the_only_copy(FileOperationKind kind)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, copied) = await CrashAsync(s, kind, "prepared", "kilit.pdf", 35);
        File.Delete(source);
        s.Fs.OnMove = p => Path.GetFileName(p).StartsWith(".axop-", StringComparison.Ordinal) ? new IOException("simulated I/O error") : null;

        await s.Executor.RunAsync(plan, null, null, Ct);
        s.Fs.OnMove = null;
        var row = (await s.AllRowsAsync(plan))[0];
        Log($"after resume: {row.Outcome}/{row.OutcomeIssue}: {row.Detail}");
        Assert.Single(AnyCopies(s.B, copied));
        Assert.NotEqual(OperationItemOutcome.Succeeded, row.Outcome);
        Assert.Contains(".axop-", row.Detail ?? "", StringComparison.Ordinal); // the report says where the kept copy is
    }

    // Resume at Prepared: the staging file no longer verifies (damaged on disk) and the original is gone. Nothing is deleted: the damaged
    // file is all that is left of the content, and the row stops instead of starting again from a source that does not exist.
    [Fact]
    public async Task Resume_with_a_damaged_staging_copy_and_no_original_deletes_nothing()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, _) = await CrashAsync(s, FileOperationKind.Move, "prepared", "hasar.pdf", 36);
        var staging = Directory.GetFiles(s.B, ".axop-*", All).Single();
        using (var f = new FileStream(staging, FileMode.Open, FileAccess.Write))
        {
            f.Position = 10;
            f.WriteByte(0x5A);
        }

        var damaged = FileOperationSetup.Hash(staging);
        File.Delete(source);
        await s.Executor.RunAsync(plan, null, null, Ct);
        var row = (await s.AllRowsAsync(plan))[0];
        Log($"after resume: {row.Outcome}/{row.OutcomeIssue}: {row.Detail}");
        Assert.True(File.Exists(staging));
        Assert.Equal(damaged, FileOperationSetup.Hash(staging));
        OperationAssert.Outcome(row, OperationItemOutcome.Blocked, OperationIssue.VerificationFailed);
    }

    // With the original intact, a damaged staging copy is discarded and the row copies again (unchanged behaviour).
    [Fact]
    public async Task Resume_with_a_damaged_staging_copy_and_the_original_intact_copies_again()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (plan, source, copied) = await CrashAsync(s, FileOperationKind.Copy, "prepared", "hasar.pdf", 37);
        var staging = Directory.GetFiles(s.B, ".axop-*", All).Single();
        using (var f = new FileStream(staging, FileMode.Open, FileAccess.Write))
        {
            f.Position = 10;
            f.WriteByte(0x5A);
        }

        await s.Executor.RunAsync(plan, null, null, Ct);
        var row = (await s.AllRowsAsync(plan))[0];
        OperationAssert.Outcome(row, OperationItemOutcome.Succeeded);
        Assert.Equal(copied, FileOperationSetup.Hash(source));
        Assert.Single(VisibleCopies(s.B, copied));
        FileOperationSetup.AssertNoStaging(s.B);
    }

    // Group commit (up to 64 files share journal transactions): between "prepared" and the commits, one original disappears and another
    // file takes its destination name. That row's verified copy is kept; the other rows complete normally.
    [Fact]
    public async Task Group_commit_keeps_a_verified_copy_whose_original_vanished_before_its_commit()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var sources = Enumerable.Range(0, 3).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"g{i}.bin"), 50_000, 40 + i)).ToList();
        await s.ScanAsync(s.SourceA);
        var hashes = sources.Select(FileOperationSetup.Hash).ToList();
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync([.. sources])) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        var once = false;
        string? foreign = null;
        s.Hook = (_, _, p) =>
        {
            if (p == "prepared" && !once)
            {
                once = true;
                File.Delete(sources[1]);
                foreign = FileOperationSetup.Write(Path.Combine(s.B, "g1.bin"), 700, 97);
            }
        };
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        s.Hook = null;
        var rows = await s.AllRowsAsync(plan.Id);
        foreach (var r in rows)
        {
            Log($"row {r.Seq}: {r.Outcome}/{r.OutcomeIssue}: {r.Detail}");
        }

        Assert.NotNull(foreign);
        Assert.Single(VisibleCopies(s.B, hashes[1]));
        Assert.Single(VisibleCopies(s.B, hashes[0]));
        Assert.Single(VisibleCopies(s.B, hashes[2]));
        FileOperationSetup.AssertNoStaging(s.B);
    }

    // Group commit: the commit rename of one row fails while its original is gone; its verified staging copy is not deleted.
    [Fact]
    public async Task Group_commit_with_a_failing_rename_keeps_a_copy_whose_original_vanished()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var sources = Enumerable.Range(0, 2).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"h{i}.bin"), 50_000, 50 + i)).ToList();
        await s.ScanAsync(s.SourceA);
        var hashes = sources.Select(FileOperationSetup.Hash).ToList();
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync([.. sources])) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        var staging0 = Path.Combine(s.B, FileOperationExecutor.StagingNameOf(plan.Id, 0));
        s.Hook = (_, seq, p) =>
        {
            if (p == "prepared" && seq == 0)
            {
                File.Delete(sources[0]);
            }
        };
        s.Fs.OnMove = p => string.Equals(p, staging0, StringComparison.OrdinalIgnoreCase) ? new IOException("simulated I/O error") : null;
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        s.Hook = null;
        s.Fs.OnMove = null;
        var rows = await s.AllRowsAsync(plan.Id);
        foreach (var r in rows)
        {
            Log($"row {r.Seq}: {r.Outcome}/{r.OutcomeIssue}: {r.Detail}");
        }

        Assert.Single(AnyCopies(s.B, hashes[0]));
        Assert.Single(VisibleCopies(s.B, hashes[1]));
    }

    // Cancelling a group discards its verified, not yet journaled staging copies — but only those whose original is proven. A copy whose
    // original vanished meanwhile is journaled and kept, and the next run commits it.
    [Fact]
    public async Task Cancelling_a_group_keeps_a_staged_copy_whose_original_vanished()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var sources = Enumerable.Range(0, 3).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"c{i}.bin"), 50_000, 60 + i)).ToList();
        await s.ScanAsync(s.SourceA);
        var hashes = sources.Select(FileOperationSetup.Hash).ToList();
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync([.. sources])) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        s.Hook = (_, seq, p) =>
        {
            if (p == "copying" && seq == 1)
            {
                File.Delete(sources[0]);
                cts.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Executor.RunAsync(plan.Id, null, null, cts.Token));
        s.Hook = null;
        Assert.Single(AnyCopies(s.B, hashes[0]));
        Assert.Empty(AnyCopies(s.B, hashes[1])); // proven original: its staging copy was discarded as before

        await s.RestartAsync();
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var rows = await s.AllRowsAsync(plan.Id);
        foreach (var r in rows)
        {
            Log($"row {r.Seq}: {r.Outcome}/{r.OutcomeIssue}: {r.Detail}");
        }

        Assert.Single(VisibleCopies(s.B, hashes[0]));
        Assert.Single(VisibleCopies(s.B, hashes[1]));
        Assert.Single(VisibleCopies(s.B, hashes[2]));
        FileOperationSetup.AssertNoStaging(s.B);
    }
}
