using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Integrity;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Integrity;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Check #2 safety re-audit, RA-06: when a file Windows reported as recycled is not in the Recycle Bin afterwards (a setting ArchiveX could
/// not see deleted it permanently), that row does not end as a plain success, and no further file of that drive is sent to the Recycle Bin
/// in the operation: later rows keep their file, untouched, and say why — also after an interruption and resume. The Recycle Bin is
/// simulated (<see cref="TestFileSystem.DeleteInsteadOfRecycle"/>); the real one is never used.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class RecycleBinOutcomeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase));

    private sealed class Crash : Exception
    {
    }

    private static void LogRows(IEnumerable<OperationItemRecord> rows)
    {
        foreach (var r in rows)
        {
            Log($"  row {r.Seq} {r.DisplayName}: {r.Outcome}/{r.OutcomeIssue} — {r.Detail}");
        }
    }

    private static async Task<(FileOperationSetup S, string[] Sources, string[] Hashes, Guid Op)> PlanMoveAsync(int files)
    {
        var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var sources = Enumerable.Range(0, files).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"m{i}.bin"), 100_000 + i, 300 + i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(sources)) { Destination = s.B }, Ct);
        Assert.All(plan.Items, i => Assert.Equal(OperationItemAction.CopyThenRecycle, i.Action));
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Fs.DeleteInsteadOfRecycle = true;
        return (s, sources, sources.Select(FileOperationSetup.Hash).ToArray(), plan.Id);
    }

    private static async Task AssertMoveLatchedAsync(FileOperationSetup s, string[] sources, string[] hashes, Guid op)
    {
        var rows = (await s.AllRowsAsync(op)).OrderBy(r => r.Seq).ToList();
        LogRows(rows);
        Assert.Equal(1, s.Fs.RecycleCalls); // only the first file of the drive reached the shell
        OperationAssert.Outcome(rows[0], OperationItemOutcome.Succeeded, OperationIssue.NotInRecycleBin);
        Assert.Equal(hashes[0], FileOperationSetup.Hash(Path.Combine(s.B, "m0.bin"))); // the verified copy holds the content
        Assert.NotNull(await s.Library.Catalog.FindByPathAsync(Path.Combine(s.B, "m0.bin"), Ct));
        for (var i = 1; i < sources.Length; i++)
        {
            OperationAssert.Outcome(rows[i], OperationItemOutcome.SourceKept, OperationIssue.NotInRecycleBin);
            Assert.Equal(hashes[i], FileOperationSetup.Hash(sources[i])); // the original is untouched
            Assert.Equal(hashes[i], FileOperationSetup.Hash(Path.Combine(s.B, $"m{i}.bin")));
        }

        var counts = await s.Store.CountAsync(op, Ct);
        Assert.False(counts.IsCompleteSuccess);
        Assert.True(counts.HasProblems);
        Assert.Equal(1, counts.Warnings);
        FileOperationSetup.AssertNoStaging(s.B);
    }

    [Fact]
    public async Task A_move_stops_recycling_a_drive_after_a_file_was_not_found_in_the_recycle_bin()
    {
        var (s, sources, hashes, op) = await PlanMoveAsync(3);
        using (s)
        {
            await s.Executor.RunAsync(op, null, null, Ct);
            await AssertMoveLatchedAsync(s, sources, hashes, op);
        }
    }

    [Fact]
    public async Task The_latch_survives_an_interruption_and_resume()
    {
        var (s, sources, hashes, op) = await PlanMoveAsync(3);
        using (s)
        {
            var copying = 0;
            s.Hook = (_, _, p) =>
            {
                if (p == "copying" && ++copying == 2)
                {
                    throw new Crash(); // the first row is finished (not in the Recycle Bin); the job dies on the second
                }
            };
            await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(op, null, null, Ct));
            s.Hook = null;
            await s.RestartAsync();
            await s.Executor.RunAsync(op, null, null, Ct);
            await AssertMoveLatchedAsync(s, sources, hashes, op);
        }
    }

    [Fact]
    public async Task Duplicate_clean_up_stops_recycling_a_drive_after_a_copy_was_not_found_in_the_recycle_bin()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var keeps = Enumerable.Range(0, 3).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"d{i}.jpg"), 20_000 + i, 400 + i)).ToArray();
        var extras = keeps.Select(k => Path.Combine(s.B, Path.GetFileNameWithoutExtension(k) + " kopya.jpg")).ToArray();
        for (var i = 0; i < keeps.Length; i++)
        {
            File.Copy(keeps[i], extras[i]);
        }

        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(s.SourceB);
        var hashes = new List<LocationHash>();
        var targets = new List<OperationTarget>();
        foreach (var p in keeps.Concat(extras))
        {
            var item = await s.ItemAtAsync(p);
            var location = (await s.Library.Catalog.GetLocationsAsync(item.Id, Ct)).Single(l => string.Equals(l.Path, p, StringComparison.OrdinalIgnoreCase));
            hashes.Add(new LocationHash(location.Id, ContentHash.Parse(FileOperationSetup.Hash(p)), location.SizeBytes, location.LastWriteUtc, s.Library.Clock.UtcNow));
            if (extras.Contains(p))
            {
                targets.Add(new OperationTarget(item.Id, location.Id));
            }
        }

        await s.Library.Get<IDuplicateCatalog>().SaveHashesAsync(hashes, Ct);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Recycle, targets), Ct);
        Assert.All(plan.Items, i => Assert.Equal(OperationItemAction.Recycle, i.Action));
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Fs.DeleteInsteadOfRecycle = true;
        var extraHashes = extras.Select(FileOperationSetup.Hash).ToArray();

        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        var rows = (await s.AllRowsAsync(plan.Id)).OrderBy(r => r.Seq).ToList();
        LogRows(rows);
        Assert.Equal(1, s.Fs.RecycleCalls);
        OperationAssert.Outcome(rows[0], OperationItemOutcome.Succeeded, OperationIssue.NotInRecycleBin);
        Assert.False(File.Exists(rows[0].SourcePath));
        Assert.True(File.Exists(rows[0].KeepPath)); // its duplicate holds the content
        foreach (var row in rows.Skip(1))
        {
            OperationAssert.Outcome(row, OperationItemOutcome.Skipped, OperationIssue.NotInRecycleBin);
            Assert.Equal(extraHashes[Array.FindIndex(extras, e => string.Equals(e, row.SourcePath, StringComparison.OrdinalIgnoreCase))], FileOperationSetup.Hash(row.SourcePath!));
        }

        var counts = await s.Store.CountAsync(plan.Id, Ct);
        Assert.False(counts.IsCompleteSuccess);
        Assert.Equal(1, counts.Warnings);
    }
}
