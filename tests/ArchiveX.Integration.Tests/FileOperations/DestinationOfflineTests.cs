using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Check #2 safety re-audit, RA-02 residual: with the <b>destination</b> unreachable after a crash, ArchiveX's verified copy may still
/// exist there. "No staging file" must not be read as "nothing of ours exists": the row must not end Rolled back (or Skipped) while the
/// copy sits on the unplugged drive.
/// <list type="bullet">
/// <item>The destination's drive is not connected: the job stops (transient, resumable), nothing is deleted or finished; once the drive
/// is back the same action ends the row as it would have without the interruption. Simulated with a session-only drive letter
/// (<see cref="SubstDrive"/>) mapped to a test folder.</item>
/// <item>The drive is there but the destination folder is gone (moved or deleted by the user): the row ends "needs review" naming where
/// ArchiveX's copy was; nothing is deleted.</item>
/// </list>
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class DestinationOfflineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase));

    private sealed class Crash : Exception
    {
    }

    private static readonly EnumerationOptions All = new() { AttributesToSkip = 0 };

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder, "*", All).Select(Path.GetFileName).Order(StringComparer.Ordinal));

    private static async Task<(string Source, string Hash, Guid Op)> CrashAsync(FileOperationSetup s, FileOperationKind kind, string point, string destination)
    {
        var source = FileOperationSetup.Write(Path.Combine(s.A, "rapor.pdf"), 250_000, 501);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, await s.TargetsAsync(source)) { Destination = destination }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Hook = (_, _, p) =>
        {
            if (p == point)
            {
                throw new Crash();
            }
        };
        await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();
        return (source, hash, plan.Id);
    }

    [Theory]
    [InlineData(FileOperationKind.Move, "prepared", true, true)]
    [InlineData(FileOperationKind.Move, "prepared", true, false)]
    [InlineData(FileOperationKind.Move, "prepared", false, true)]
    [InlineData(FileOperationKind.Move, "prepared", false, false)]
    [InlineData(FileOperationKind.Copy, "prepared", true, true)]
    [InlineData(FileOperationKind.Copy, "prepared", true, false)]
    [InlineData(FileOperationKind.Move, "committed", true, true)]
    [InlineData(FileOperationKind.Move, "committed", true, false)]
    [InlineData(FileOperationKind.Move, "committed", false, true)]
    public async Task A_destination_drive_that_is_not_connected_stops_the_job_instead_of_guessing(FileOperationKind kind, string point, bool originalGone, bool rollback)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var folder = s.Library.Directory.Combine("Removable");
        Directory.CreateDirectory(folder);
        var drive = SubstDrive.Create(folder);
        Assert.SkipWhen(drive is null, SubstDrive.SkipReason ?? "no drive letter");
        try
        {
            s.Fs.ExtraRoots.Add(drive!.Root);
            await s.Sources.RegisterAsync(drive.Root, "USB", Ct);
            var (source, hash, op) = await CrashAsync(s, kind, point, drive.Root);
            if (originalGone)
            {
                File.Delete(source);
            }

            var letter = drive.Letter;
            drive.Remove(); // unplugged: ArchiveX's copy is on it, unreachable
            Log($"{kind} crashed at {point}; original {(originalGone ? "gone" : "intact")}; destination unplugged (holds {Listing(folder)})");
            if (rollback)
            {
                await s.Store.RequestRollbackAsync(op, Ct);
            }

            var stopped = await Record.ExceptionAsync(() => s.Executor.RunAsync(op, null, null, Ct));
            var row = (await s.AllRowsAsync(op))[0];
            Log($"  {(rollback ? "roll back" : "resume")} while unplugged: {stopped?.GetType().Name} {stopped?.Message}; row {row.Step} {row.Outcome}/{row.OutcomeIssue} — {row.Detail}");
            Assert.Equal(OperationItemOutcome.None, row.Outcome); // not finished on a guess
            Assert.True(Assert.IsType<JobFailedException>(stopped).Transient);
            Assert.Contains(hash, Directory.GetFiles(folder, "*", All).Select(FileOperationSetup.Hash));
            if (!originalGone)
            {
                Assert.Equal(hash, FileOperationSetup.Hash(source));
            }

            // The drive is back (same letter): the same action finishes the row truthfully, and the content still exists.
            drive = SubstDrive.Create(folder);
            Assert.SkipWhen(drive is null || drive.Letter != letter, "the drive letter could not be mapped again");
            await s.Executor.RunAsync(op, null, null, Ct);
            row = (await s.AllRowsAsync(op))[0];
            Log($"  after reconnecting: row {row.Outcome}/{row.OutcomeIssue} — {row.Detail}; destination = {Listing(folder)}");
            Assert.NotEqual(OperationItemOutcome.None, row.Outcome);
            Assert.Contains(hash, Directory.GetFiles(folder, "*", All).Concat(File.Exists(source) ? [source] : []).Select(FileOperationSetup.Hash));
            if (originalGone)
            {
                Assert.NotEqual(OperationItemOutcome.RolledBack, row.Outcome);
                Assert.NotNull(await s.Library.Catalog.FindByPathAsync(Path.Combine(drive!.Root, "rapor.pdf"), Ct));
            }
            else if (rollback)
            {
                OperationAssert.Outcome(row, OperationItemOutcome.RolledBack);
                FileOperationSetup.AssertNoStaging(folder);
            }
        }
        finally
        {
            drive?.Dispose();
        }
    }

    [Theory]
    [InlineData(FileOperationKind.Move, "prepared", true)]
    [InlineData(FileOperationKind.Move, "prepared", false)]
    [InlineData(FileOperationKind.Copy, "prepared", true)]
    [InlineData(FileOperationKind.Move, "committed", true)]
    [InlineData(FileOperationKind.Move, "committed", false)]
    public async Task A_destination_folder_that_was_moved_away_is_reported_with_the_copys_path_never_as_rolled_back(FileOperationKind kind, string point, bool rollback)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var (source, hash, op) = await CrashAsync(s, kind, point, s.B);
        File.Delete(source);
        var away = s.B + " (moved by the user)";
        Directory.Move(s.B, away);
        if (rollback)
        {
            await s.Store.RequestRollbackAsync(op, Ct);
        }

        await s.Executor.RunAsync(op, null, null, Ct);
        var row = (await s.AllRowsAsync(op))[0];
        Log($"{kind} crashed at {point}; original gone; destination folder moved away; {(rollback ? "roll back" : "resume")}: {row.Outcome}/{row.OutcomeIssue} — {row.Detail}");
        OperationAssert.Outcome(row, OperationItemOutcome.Blocked, OperationIssue.DestinationUnavailable);
        Assert.Contains(s.B, row.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(hash, Directory.GetFiles(away, "*", All).Select(FileOperationSetup.Hash)); // nothing was deleted
    }
}
