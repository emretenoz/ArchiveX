using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Check #2 safety re-audit SR-06: ArchiveX keeps its verified copy as "name (n).ext" when the original is not provably intact and a
/// foreign file took the planned name. A crash right after that rename and before the journal records it must not leave a row that says
/// "rolled back" (or "copy vanished") with no pointer: the next run finds the kept copy by its file id and verified SHA-256, reports it
/// with its name, and catalogues it exactly as the run without a crash does.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class KeptCopyRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase));

    private sealed class Crash : Exception
    {
    }

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0 }).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static void CrashAt(FileOperationSetup s, string point) =>
        s.Hook = (_, _, p) =>
        {
            if (p == point)
            {
                throw new Crash();
            }
        };

    /// <summary>Crashes a copy or cross-volume move of belge.pdf at Prepared, then a foreign file takes the planned name and the original goes.</summary>
    private static async Task<(FileOperationSetup S, string Source, string Hash, string ForeignHash, Guid Op, LibraryItem Item)> PreparedThenOriginalGoneAsync(FileOperationKind kind)
    {
        var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "belge.pdf"), 300_000, 141);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(source);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        CrashAt(s, "prepared");
        await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();
        var foreign = FileOperationSetup.Write(Path.Combine(s.B, "belge.pdf"), 1234, 178);
        File.Delete(source);
        return (s, source, hash, FileOperationSetup.Hash(foreign), plan.Id, item);
    }

    private static async Task AssertKeptCopyRecordedAsync(FileOperationSetup s, Guid op, FileOperationKind kind, LibraryItem item, string hash, string foreignHash)
    {
        var row = (await s.AllRowsAsync(op))[0];
        var kept = Path.Combine(s.B, "belge (2).pdf");
        Log($"  row: {row.Outcome}/{row.OutcomeIssue} — {row.Detail}; B = {Listing(s.B)}");
        Assert.Equal(hash, FileOperationSetup.Hash(kept));
        Assert.Equal(foreignHash, FileOperationSetup.Hash(Path.Combine(s.B, "belge.pdf")));
        FileOperationSetup.AssertNoStaging(s.B);
        OperationAssert.Outcome(row, OperationItemOutcome.Succeeded);
        Assert.Contains("belge (2).pdf", row.Detail ?? string.Empty, StringComparison.Ordinal);

        // Catalogued exactly as without the crash: a move moves the item's location to the kept copy; a copy adds a location for it.
        var locations = await s.Library.Catalog.GetLocationsAsync(item.Id, Ct);
        Log("  locations: " + string.Join(" | ", locations.Select(l => l.Path + " " + l.Availability)));
        Assert.Contains(locations, l => string.Equals(l.Path, kept, StringComparison.OrdinalIgnoreCase) && l.Availability == AvailabilityStatus.Available);
        if (kind == FileOperationKind.Move)
        {
            Assert.DoesNotContain(locations, l => string.Equals(l.Path, Path.Combine(s.A, "belge.pdf"), StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(item.Id, (await s.Library.Catalog.FindByPathAsync(kept, Ct))?.Id);
    }

    // SR-06 as the auditor ran it, for a copy and a move: the roll-back keeps the copy as "belge (2).pdf" and crashes before its journal write.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task A_crash_after_the_roll_back_kept_the_copy_under_another_name_reports_and_catalogues_it(FileOperationKind kind)
    {
        var (s, _, hash, foreignHash, op, item) = await PreparedThenOriginalGoneAsync(kind);
        using (s)
        {
            await s.Store.RequestRollbackAsync(op, Ct);
            CrashAt(s, "kept");
            await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(op, null, null, Ct));
            s.Hook = null;
            await s.RestartAsync();
            Log($"{kind}: crashed after keep; B = {Listing(s.B)}");

            await s.Executor.RunAsync(op, null, null, Ct);
            await AssertKeptCopyRecordedAsync(s, op, kind, item, hash, foreignHash);

            // Repeating changes nothing.
            var before = Listing(s.B);
            await s.Store.RequestRollbackAsync(op, Ct);
            await s.Executor.RunAsync(op, null, null, Ct);
            Assert.Equal(before, Listing(s.B));
        }
    }

    // The same crash on the forward path: Resume keeps the copy as "belge (2).pdf" and crashes before its journal write; Resume again.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task A_crash_after_resume_kept_the_copy_under_another_name_reports_and_catalogues_it(FileOperationKind kind)
    {
        var (s, _, hash, foreignHash, op, item) = await PreparedThenOriginalGoneAsync(kind);
        using (s)
        {
            CrashAt(s, "kept");
            await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(op, null, null, Ct));
            s.Hook = null;
            await s.RestartAsync();
            Log($"{kind}: crashed after keep (resume); B = {Listing(s.B)}");

            await s.Executor.RunAsync(op, null, null, Ct);
            await AssertKeptCopyRecordedAsync(s, op, kind, item, hash, foreignHash);
        }
    }

    // Only ArchiveX's own copy is adopted: a file the user saved as "belge (2).pdf" with other content is never taken for it.
    [Fact]
    public async Task A_foreign_file_with_the_kept_name_is_not_taken_for_the_kept_copy()
    {
        var (s, _, hash, foreignHash, op, _) = await PreparedThenOriginalGoneAsync(FileOperationKind.Move);
        using (s)
        {
            var other = FileOperationSetup.Write(Path.Combine(s.B, "belge (2).pdf"), 300_000, 999);
            var otherHash = FileOperationSetup.Hash(other);
            await s.Store.RequestRollbackAsync(op, Ct);
            await s.Executor.RunAsync(op, null, null, Ct);
            var row = (await s.AllRowsAsync(op))[0];
            Log($"  row: {row.Outcome}/{row.OutcomeIssue} — {row.Detail}; B = {Listing(s.B)}");
            Assert.Equal(otherHash, FileOperationSetup.Hash(other));
            Assert.Equal(foreignHash, FileOperationSetup.Hash(Path.Combine(s.B, "belge.pdf")));
            Assert.Equal(hash, FileOperationSetup.Hash(Path.Combine(s.B, "belge (3).pdf")));
            Assert.Contains("belge (3).pdf", row.Detail ?? string.Empty, StringComparison.Ordinal);
        }
    }
}
