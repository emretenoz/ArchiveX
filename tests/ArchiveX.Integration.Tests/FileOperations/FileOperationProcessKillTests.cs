using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Reliability;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 19 acceptance, real process termination: <c>ArchiveX.CrashHelper</c> runs a cross-volume move of a 24 MiB synthetic file as a
/// real job and is killed with Process.Kill at each durable point (no finally blocks run, handles are closed by Windows). This process
/// then opens the library like the next start of the app: the job is Interrupted and waits for the user; the source is intact or a
/// verified destination exists — never neither; Resume completes the move, Roll back restores the state before it where that is safe.
/// Process-kill evidence only: power loss also loses the drive's write cache (docs/FILE_OPERATIONS.md §9).
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class FileOperationProcessKillTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("copying", false)]
    [InlineData("prepared", false)]
    [InlineData("committed", false)]
    [InlineData("source-removed", false)]
    [InlineData("copying", true)]
    [InlineData("prepared", true)]
    [InlineData("committed", true)]
    [InlineData("source-removed", true)]
    public async Task Killing_the_process_at_any_step_of_a_cross_volume_move_never_loses_the_file(string point, bool rollBack)
    {
        var directory = new TestDirectory();
        var lines = await ProcessKillTests.RunAndKillAsync(directory.Combine("appdata"), "KILL-ME", null, "fileop", point, directory.Path);
        Assert.Contains("AT " + point, lines);
        var source = directory.Combine("A", "büyük video.mp4");
        var dest = directory.Combine("B", "büyük video.mp4");
        var data = new byte[24 * 1024 * 1024];
        new Random(19).NextBytes(data);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));

        using var s = await FileOperationSetup.OpenAsync(directory, new FileOperationOptions { ForceCrossVolume = true });
        OperationAssert.SourceOrVerifiedDestination(source, dest, hash, s.Fs);
        if (point == "copying")
        {
            // A half-written staging file is all that exists at the destination; it never carries the final name.
            Assert.False(File.Exists(dest));
            Assert.Single(Directory.GetFiles(directory.Combine("B"), ".axop-*", new EnumerationOptions { AttributesToSkip = 0 }));
        }

        var scheduler = s.Library.Get<JobScheduler>();
        await scheduler.StartAsync(Ct); // start-up reconciliation: Running → Interrupted
        var op = Assert.Single(await s.Service.ListAsync(10, Ct));
        var job = await s.Library.Get<IJobStore>().GetAsync(op.JobId!.Value, Ct);
        Assert.Equal(JobState.Interrupted, job!.State); // file operations wait for the user after an unexpected end

        Assert.True(rollBack ? await s.Service.RollBackAsync(op.Id, Ct) : await s.Service.ResumeAsync(op.Id, Ct));
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(op.JobId.Value, TimeSpan.FromMinutes(2))).State);
        var row = (await s.AllRowsAsync(op.Id))[0];
        var recycled = Directory.Exists(directory.Combine("$simulated-recycle-bin")) ? Directory.GetFiles(directory.Combine("$simulated-recycle-bin")).Length : 0;
        if (!rollBack || point == "source-removed")
        {
            OperationAssert.Outcome(row, OperationItemOutcome.Succeeded);
            Assert.False(File.Exists(source));
            Assert.Equal(hash, FileOperationSetup.Hash(dest));
            Assert.Equal(1, recycled);
            Assert.NotNull(await s.Library.Catalog.FindByPathAsync(dest, Ct));
        }
        else
        {
            Assert.Contains(row.Outcome, new[] { OperationItemOutcome.RolledBack, OperationItemOutcome.NotStarted });
            Assert.Equal(hash, FileOperationSetup.Hash(source));
            Assert.False(File.Exists(dest));
            Assert.Equal(0, recycled);
            Assert.NotNull(await s.Library.Catalog.FindByPathAsync(source, Ct));
        }

        FileOperationSetup.AssertNoStaging(directory.Path);
        Assert.Equal(FileOperationState.Finished, (await s.Service.GetAsync(op.Id, Ct))!.State);
        await scheduler.StopAsync(Ct);
    }
}
