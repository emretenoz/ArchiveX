using ArchiveX.Application.FileOperations;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Targeted verification of the SR-06 fix: re-entry now searches for a copy kept as "name (n).ext" by id/size and SHA-256.
/// That search must never make ArchiveX delete (or misreport) the USER's own file with identical content and such a name.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class TargetedVerificationProbes
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase));

    private sealed class Crash : Exception
    {
    }

    private static string Listing(string folder) =>
        string.Join(", ", Directory.GetFiles(folder, "*", new EnumerationOptions { AttributesToSkip = 0 }).Select(Path.GetFileName));

    [Theory]
    [InlineData(FileOperationKind.Copy, true, true)]
    [InlineData(FileOperationKind.Copy, true, false)]
    [InlineData(FileOperationKind.Move, true, true)]
    [InlineData(FileOperationKind.Move, true, false)]
    [InlineData(FileOperationKind.Move, false, true)]
    [InlineData(FileOperationKind.Move, false, false)]
    public async Task The_users_own_identical_file_named_like_a_kept_copy_is_never_deleted(FileOperationKind kind, bool originalIntact, bool rollback)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "belge.pdf"), 300_000, 91);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Hook = (_, _, p) =>
        {
            if (p == "prepared")
            {
                throw new Crash();
            }
        };
        await Assert.ThrowsAsync<Crash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();

        // The user's own files, made independently: a backup with identical content under "belge (2).pdf", and another file at the planned name.
        var users = Path.Combine(s.B, "belge (2).pdf");
        File.Copy(source, users);
        var usersTime = new DateTime(2020, 2, 2, 2, 2, 2, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(users, usersTime);
        var planned = FileOperationSetup.Write(Path.Combine(s.B, "belge.pdf"), 4321, 92);
        var plannedHash = FileOperationSetup.Hash(planned);
        if (!originalIntact)
        {
            File.Delete(source);
        }

        Log($"{kind}, original {(originalIntact ? "intact" : "gone")}, {(rollback ? "roll back" : "resume")}; before: B = {Listing(s.B)}");
        if (rollback)
        {
            await s.Store.RequestRollbackAsync(plan.Id, Ct);
        }

        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Log($"  {row.Outcome}/{row.OutcomeIssue} — {row.Detail}");
        Log($"  after: A = {Listing(s.A)}; B = {Listing(s.B)}");

        Assert.True(File.Exists(users), "The user's own identical file was removed.");
        Assert.Equal(hash, FileOperationSetup.Hash(users));
        Assert.Equal(usersTime, File.GetLastWriteTimeUtc(users));
        Assert.Equal(plannedHash, FileOperationSetup.Hash(planned));
        var copies = Directory.GetFiles(s.B, "*", new EnumerationOptions { AttributesToSkip = 0 }).Count(f => FileOperationSetup.Hash(f) == hash);
        if (!originalIntact)
        {
            // The content must exist in a file that is ArchiveX's kept copy or the user's — at least the user's; the kept copy too.
            Assert.True(copies >= 2, $"expected ArchiveX's kept copy next to the user's file, found {copies} file(s) with the content");
        }

        // Running everything again must not remove anything either.
        var before = Listing(s.B);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        await s.Store.RequestRollbackAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        Assert.Equal(before, Listing(s.B));
        Assert.True(File.Exists(users));
    }
}
