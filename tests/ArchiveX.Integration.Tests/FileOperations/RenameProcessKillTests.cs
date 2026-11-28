using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Jobs;
using ArchiveX.Integration.Tests.Reliability;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 20, real process termination: <c>ArchiveX.CrashHelper</c> runs a bulk rename (or, after a finished rename, its undo) of three
/// synthetic files as a real job and is killed with Process.Kill at the last row's prepared or source-removed point (no finally blocks
/// run). This process then opens the library like the next start of the app: the job waits for the user; every file exists exactly
/// once under its old or new name with its content; Resume completes the operation and Roll back restores the state before it, and
/// the catalog agrees with the disk in every case. Process-kill evidence only (docs/FILE_OPERATIONS.md §9).
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class RenameProcessKillTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("rename", "prepared", false)]
    [InlineData("rename", "source-removed", false)]
    [InlineData("rename", "prepared", true)]
    [InlineData("rename", "source-removed", true)]
    [InlineData("undo", "prepared", false)]
    [InlineData("undo", "source-removed", false)]
    [InlineData("undo", "prepared", true)]
    [InlineData("undo", "source-removed", true)]
    public async Task Killing_the_process_during_a_rename_or_its_undo_never_loses_or_duplicates_a_file(string phase, string point, bool rollBack)
    {
        var directory = new TestDirectory();
        var lines = await ProcessKillTests.RunAndKillAsync(directory.Combine("appdata"), "KILL-ME", null, "renameop", point, directory.Path, phase);
        Assert.Contains("KILL-ME", lines);
        var hashes = Enumerable.Range(1, 3).Select(i =>
        {
            var data = new byte[64 * 1024 + i];
            new Random(i).NextBytes(data);
            return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
        }).Order(StringComparer.Ordinal).ToArray();
        var folder = directory.Combine("A");
        string[] Names() => Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;
        var original = new[] { "çekim 1.jpg", "çekim 2.jpg", "çekim 3.jpg" };
        var renamed = new[] { "Kapadokya 01.jpg", "Kapadokya 02.jpg", "Kapadokya 03.jpg" };

        using var s = await FileOperationSetup.OpenAsync(directory);
        Assert.Equal(hashes, Directory.GetFiles(folder).Select(FileOperationSetup.Hash).Order(StringComparer.Ordinal)); // exactly once each

        var scheduler = s.Library.Get<JobScheduler>();
        await scheduler.StartAsync(Ct); // start-up reconciliation: Running → Interrupted
        var interrupted = (await s.Service.ListAsync(10, Ct)).Single(o => o.State == FileOperationState.Approved);
        Assert.Equal(phase == "undo" ? FileOperationKind.Undo : FileOperationKind.Rename, interrupted.Kind);
        Assert.Equal(JobState.Interrupted, (await s.Library.Get<IJobStore>().GetAsync(interrupted.JobId!.Value, Ct))!.State);

        Assert.True(rollBack ? await s.Service.RollBackAsync(interrupted.Id, Ct) : await s.Service.ResumeAsync(interrupted.Id, Ct));
        Assert.Equal(JobState.Completed, (await scheduler.WaitAsync(interrupted.JobId.Value, TimeSpan.FromMinutes(2))).State);
        Assert.Equal(FileOperationState.Finished, (await s.Service.GetAsync(interrupted.Id, Ct))!.State);

        // Resumed: the operation's result. Rolled back: the state before it (the renames of one group commit are reversed together).
        var expected = (phase, rollBack) switch
        {
            ("rename", false) => renamed,
            ("rename", true) => original,
            ("undo", false) => original,
            _ => renamed,
        };
        Assert.Equal(expected, Names());
        Assert.Equal(hashes, Directory.GetFiles(folder).Select(FileOperationSetup.Hash).Order(StringComparer.Ordinal));
        foreach (var file in Directory.GetFiles(folder))
        {
            var item = await s.ItemAtAsync(file);
            Assert.Equal(Path.GetFileName(file), item.DisplayName);
        }

        await s.ScanAsync(s.SourceA);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new Application.Catalog.ItemQuery(), Ct));
        await scheduler.StopAsync(Ct);
    }
}
