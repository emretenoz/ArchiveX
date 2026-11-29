using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Storage.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Safety re-audit probes for RA-02. One invariant, checked on disk by SHA-256 after every sequence: the content of every file the
/// operation was given still exists somewhere (original place or destination folder), and no foreign file was changed or removed.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class SafetyReauditProbes
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase));

    private sealed class Crash : Exception
    {
    }

    private static List<string> HashesUnder(string folder) =>
        Directory.GetFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0, RecurseSubdirectories = true }).Select(FileOperationSetup.Hash).ToList();

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0 }).Select(Path.GetFileName));

    private static async Task<(FileOperationSetup S, string Source, string Hash, Guid Op)> CrashAsync(FileOperationKind kind, string point)
    {
        var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "belge.pdf"), 300_000, 41);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        if (point == "finish")
        {
            ((SqliteFileOperationStore)s.Store).BeforeFinishCommit = (_, _) => throw new Crash();
        }
        else
        {
            s.Hook = (_, _, p) =>
            {
                if (p == point)
                {
                    throw new Crash();
                }
            };
        }

        await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        ((SqliteFileOperationStore)s.Store).BeforeFinishCommit = null;
        await s.RestartAsync();
        return (s, source, hash, plan.Id);
    }

    private static async Task<OperationItemRecord> RunAsync(FileOperationSetup s, Guid op, bool rollback)
    {
        if (rollback)
        {
            await s.Store.RequestRollbackAsync(op, Ct);
        }

        await s.Executor.RunAsync(op, null, null, Ct);
        var row = (await s.AllRowsAsync(op))[0];
        Log($"  {(rollback ? "roll back" : "resume")}: {row.Outcome}/{row.OutcomeIssue} — {row.Detail}");
        return row;
    }

    // Original gone AND a foreign file took the destination name, then Roll back or Resume, at every crash point.
    [Theory]
    [InlineData(FileOperationKind.Copy, "prepared", true)]
    [InlineData(FileOperationKind.Copy, "prepared", false)]
    [InlineData(FileOperationKind.Move, "prepared", true)]
    [InlineData(FileOperationKind.Move, "prepared", false)]
    [InlineData(FileOperationKind.Move, "committed", true)]
    [InlineData(FileOperationKind.Move, "committed", false)]
    [InlineData(FileOperationKind.Copy, "finish", true)]
    [InlineData(FileOperationKind.Copy, "finish", false)]
    public async Task Original_gone_and_foreign_file_at_the_destination_name(FileOperationKind kind, string point, bool rollback)
    {
        var (s, source, hash, op) = await CrashAsync(kind, point);
        using (s)
        {
            var dest = Path.Combine(s.B, "belge.pdf");
            File.Delete(source);
            string? foreignHash = null;
            if (!File.Exists(dest))
            {
                FileOperationSetup.Write(dest, 1234, 77); // somebody else's file with the planned name
                foreignHash = FileOperationSetup.Hash(dest);
            }

            Log($"{kind} crashed at {point}; before: B = {Listing(s.B)}");
            await RunAsync(s, op, rollback);
            Log($"  after: B = {Listing(s.B)}");
            Assert.Contains(hash, HashesUnder(s.B));
            if (foreignHash is not null)
            {
                Assert.Equal(foreignHash, FileOperationSetup.Hash(dest)); // the foreign file is untouched, under its name
            }

            // Repeating either action, in either order, changes nothing.
            var before = Listing(s.B);
            await s.Executor.RunAsync(op, null, null, Ct);
            await s.Store.RequestRollbackAsync(op, Ct);
            await s.Executor.RunAsync(op, null, null, Ct);
            Assert.Equal(before, Listing(s.B));
            Assert.Contains(hash, HashesUnder(s.B));
        }
    }

    // The original is rewritten in place with the same size and the same write time (only a hash can tell), then Roll back.
    [Theory]
    [InlineData(FileOperationKind.Copy, "prepared")]
    [InlineData(FileOperationKind.Move, "prepared")]
    [InlineData(FileOperationKind.Move, "committed")]
    [InlineData(FileOperationKind.Copy, "finish")]
    public async Task Original_rewritten_with_the_same_size_and_time_then_roll_back(FileOperationKind kind, string point)
    {
        var (s, source, hash, op) = await CrashAsync(kind, point);
        using (s)
        {
            var time = File.GetLastWriteTimeUtc(source);
            var other = new byte[300_000];
            new Random(999).NextBytes(other);
            File.WriteAllBytes(source, other);
            File.SetLastWriteTimeUtc(source, time);
            var newHash = FileOperationSetup.Hash(source);
            Log($"{kind} crashed at {point}; original rewritten in place (same size, same time)");
            await RunAsync(s, op, rollback: true);
            Log($"  after: A = {Listing(s.A)}; B = {Listing(s.B)}");
            Assert.Equal(newHash, FileOperationSetup.Hash(source)); // the newer original is untouched
            Assert.Contains(hash, HashesUnder(s.B));                // the earlier content survives in ArchiveX's copy
        }
    }

    // A crash INSIDE the roll-back, right after the copy was kept under its final name and before the journal knows.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task A_crash_inside_the_roll_back_then_roll_back_or_resume_again(FileOperationKind kind)
    {
        var (s, source, hash, op) = await CrashAsync(kind, "prepared");
        using (s)
        {
            File.Delete(source);
            await s.Store.RequestRollbackAsync(op, Ct);
            s.Hook = (_, _, p) =>
            {
                if (p == "kept")
                {
                    throw new Crash();
                }
            };
            await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(op, null, null, Ct));
            s.Hook = null;
            await s.RestartAsync();
            Log($"{kind}: crashed inside roll back; B = {Listing(s.B)}");
            Assert.Contains(hash, HashesUnder(s.B));
            await RunAsync(s, op, rollback: true);
            Log($"  after second roll back: B = {Listing(s.B)}");
            Assert.Contains(hash, HashesUnder(s.B));
            Assert.Single(HashesUnder(s.B), h => h == hash); // exactly one copy, no litter
            FileOperationSetup.AssertNoStaging(s.B);
        }
    }

    // Crash right after the copy was kept as "name (2).ext" (a foreign file has the planned name), then Resume or Roll back:
    // is the kept copy still reported, or does the row claim "rolled back" while the only copy sits under an unreported name?
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_crash_after_keeping_the_copy_under_another_name_is_still_reported_truthfully(bool rollback)
    {
        var (s, source, hash, op) = await CrashAsync(FileOperationKind.Move, "prepared");
        using (s)
        {
            var original = await s.ItemAtAsync(source);
            FileOperationSetup.Write(Path.Combine(s.B, "belge.pdf"), 1234, 78);
            File.Delete(source);
            await s.Store.RequestRollbackAsync(op, Ct);
            s.Hook = (_, _, p) =>
            {
                if (p == "kept")
                {
                    throw new Crash();
                }
            };
            await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(op, null, null, Ct));
            s.Hook = null;
            await s.RestartAsync();
            Log($"crashed after keep; B = {Listing(s.B)}");
            await s.Executor.RunAsync(op, null, null, Ct);
            var row = (await s.AllRowsAsync(op))[0];
            Log($"  second run: {row.Outcome}/{row.OutcomeIssue} — {row.Detail}");
            var kept = Path.Combine(s.B, "belge (2).pdf");
            var catalogued = await s.Library.Catalog.FindByPathAsync(kept, Ct);
            Log($"  B = {Listing(s.B)}; kept copy catalogued: {catalogued is not null}; original item's locations: " +
                string.Join(" | ", (await s.Library.Catalog.GetLocationsAsync(original.Id, Ct)).Select(l => l.Path + " " + l.Availability)));
            Assert.Contains(hash, HashesUnder(s.B)); // content is safe either way
            Assert.True(row.Outcome != OperationItemOutcome.RolledBack && ((row.Detail ?? string.Empty).Contains("(2)", StringComparison.Ordinal) || catalogued is not null),
                "The row says rolled back / gives no pointer although the only copy now lives under an unreported name.");
            _ = rollback;
        }
    }

    // Group copy (several files staged before one journal write), cancelled after the first file's original vanished.
    [Fact]
    public async Task A_cancelled_group_keeps_the_verified_copy_of_a_file_whose_original_vanished()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(0, 4).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"g{i}.bin"), 200_000 + i, 50 + i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var hashes = files.Select(FileOperationSetup.Hash).ToArray();
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(files)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var copied = 0;
        string? vanished = null;
        s.Hook = (_, seq, p) =>
        {
            if (p == "copying" && Interlocked.Increment(ref copied) == 3)
            {
                // Two files are staged and verified but not journaled; the original of the first one disappears, and the user cancels.
                var first = Directory.GetFiles(s.A).OrderBy(f => f).First();
                vanished = FileOperationSetup.Hash(first);
                File.Delete(first);
                cts.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => s.Executor.RunAsync(plan.Id, null, null, cts.Token));
        s.Hook = null;
        Log($"after cancel: A = {Listing(s.A)}; B = {Listing(s.B)}");
        foreach (var row in await s.AllRowsAsync(plan.Id))
        {
            Log($"  row {row.Seq}: step {row.Step} {row.Outcome}/{row.OutcomeIssue} {row.Detail}");
        }

        Assert.NotNull(vanished);
        Assert.Contains(vanished!, HashesUnder(s.B));

        // Then Roll back the rest: the vanished file's content must still be there; the others' originals are intact.
        await s.Store.RequestRollbackAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        Log($"after roll back: A = {Listing(s.A)}; B = {Listing(s.B)}");
        var everywhere = HashesUnder(s.A).Concat(HashesUnder(s.B)).ToList();
        Assert.All(hashes, h => Assert.Contains(h, everywhere));
    }

    // Pending row with a COMPLETE staging file the journal does not know (crash before the journal write), original gone.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_complete_but_unjournaled_staging_copy_survives_when_the_original_is_gone(bool rollback)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "son.bin"), 250_000, 61);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);

        // What a kill between "staging verified" and the journal's Prepared leaves: the complete copy under the staging name, row Pending.
        var staging = Path.Combine(s.B, FileOperationExecutor.StagingNameOf(plan.Id, 0));
        File.Copy(source, staging);
        File.Delete(source);
        Log($"before: B = {Listing(s.B)}");
        await RunAsync(s, plan.Id, rollback);
        Log($"  after: B = {Listing(s.B)}");
        Assert.Contains(hash, HashesUnder(s.B));
    }
}
