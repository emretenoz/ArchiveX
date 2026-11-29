using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Security;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>Check #2 audit probes. Each test states a documented guarantee; a failure is evidence for a finding.</summary>
[Collection(FileOperationTestGroup.Name)]
public class Check2AuditTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private sealed class SimulatedCrash : Exception
    {
    }

    // FILE_OPERATIONS §5 / ADR-145: "the write time and the Mark-of-the-Web zone travel with the content".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_of_a_file_with_mark_of_the_web_keeps_its_write_time(bool crossVolumeMove)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = crossVolumeMove });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "indirilen.pdf"), 300_000, 7);
        var old = new DateTime(2019, 5, 4, 10, 20, 30, DateTimeKind.Utc);
        Assert.True(ZoneIdentifier.Write(source, ZoneIdentifier.Internet));
        File.SetLastWriteTimeUtc(source, old);
        await s.ScanAsync(s.SourceA);

        var request = crossVolumeMove
            ? new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B }
            : new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(source)) { Destination = s.B };
        var (_, rows, counts) = await s.RunAsync(request);
        var dest = Path.Combine(s.B, "indirilen.pdf");
        Log($"row: {rows[0].Outcome}/{rows[0].OutcomeIssue} {rows[0].Detail}; counts ok={counts.IsCompleteSuccess}");
        Assert.True(File.Exists(dest));
        Assert.Equal(ZoneIdentifier.Internet, ZoneIdentifier.Read(dest));
        var destWrite = File.GetLastWriteTimeUtc(dest);
        Log($"source write {old:O}, destination write {destWrite:O}");
        var item = await s.ItemAtAsync(dest);
        foreach (var l in await s.Library.Catalog.GetLocationsAsync(item.Id, Ct))
        {
            Log($"catalog location {l.Path}: last write {l.LastWriteUtc:O}");
        }

        Assert.Equal(old, destWrite);
    }

    // FILE_OPERATIONS §9: an interrupted operation "waits on the Operations page"; scans are only locked out while the job runs.
    // A scan between the crash and Resume must not detach the item (its tags, collections) from the file.
    [Theory]
    [InlineData("committed", true)]
    [InlineData("source-removed", true)]
    [InlineData("source-removed", false)]
    [InlineData("prepared", true)]
    public async Task A_scan_between_a_crash_and_resume_keeps_the_item_attached_to_the_moved_file(string point, bool crossVolume)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = crossVolume });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "belge.pdf"), 400_000, 21);
        await s.ScanAsync(s.SourceA);
        var original = await s.ItemAtAsync(source);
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

        // The user (or the watcher / a scheduled scan) scans both folders before deciding about the interrupted operation.
        await s.ScanAsync(s.SourceB);
        await s.ScanAsync(s.SourceA);

        var dest = Path.Combine(s.B, "belge.pdf");
        var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Log($"after resume: {row.Outcome}/{row.OutcomeIssue} step {row.Step}: {row.Detail}");
        Log($"source exists {File.Exists(source)}, dest exists {File.Exists(dest)}, recycles {s.Fs.Recycles}");
        var atDest = await s.Library.Catalog.FindByPathAsync(dest, Ct);
        var atSource = await s.Library.Catalog.FindByPathAsync(source, Ct);
        Log($"original item {original.Id}; item at dest {atDest?.Id}; item at source path {atSource?.Id}");
        foreach (var l in await s.Library.Catalog.GetLocationsAsync(original.Id, Ct))
        {
            Log($"original item location: {l.Path} availability {l.Availability}");
        }

        Assert.True(File.Exists(dest) || File.Exists(source));
        Assert.True(counts.IsCompleteSuccess, $"row ended {row.Outcome}/{row.OutcomeIssue}");
        Assert.NotNull(atDest);
        Assert.Equal(original.Id, atDest!.Id);
    }

    // Same question for the roll-back branch: after a scan, Roll back must leave the catalog pointing at the file.
    [Theory]
    [InlineData("source-removed", false)]
    [InlineData("committed", true)]
    public async Task A_scan_between_a_crash_and_roll_back_keeps_the_item_attached(string point, bool crossVolume)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = crossVolume });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "belge.pdf"), 400_000, 22);
        await s.ScanAsync(s.SourceA);
        var original = await s.ItemAtAsync(source);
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
        await s.ScanAsync(s.SourceB);
        await s.ScanAsync(s.SourceA);

        Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        var dest = Path.Combine(s.B, "belge.pdf");
        Log($"after roll back: {row.Outcome}/{row.OutcomeIssue}: {row.Detail}; source exists {File.Exists(source)}, dest exists {File.Exists(dest)}");
        var where = File.Exists(source) ? source : dest;
        var found = await s.Library.Catalog.FindByPathAsync(where, Ct);
        Log($"original item {original.Id}; item at the file's path {found?.Id}");
        foreach (var l in await s.Library.Catalog.GetLocationsAsync(original.Id, Ct))
        {
            Log($"original item location: {l.Path} availability {l.Availability}");
        }

        // One more scan, as the app would do later: does the catalog converge on the original item?
        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(s.SourceB);
        var later = await s.Library.Catalog.FindByPathAsync(where, Ct);
        Log($"after a later scan: item at the file's path {later?.Id}");
        Assert.NotNull(later);
        Assert.Equal(original.Id, later!.Id);
    }

    // Executor doc comment: roll-back "never touches the only copy". A copy interrupted after its file got the final name but before
    // the journal's final step; the user then removes the original (the copy is there) and chooses Roll back.
    [Fact]
    public async Task Roll_back_of_an_interrupted_copy_keeps_the_copy_when_the_original_is_gone()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var source = FileOperationSetup.Write(Path.Combine(s.A, "tek.pdf"), 300_000, 5);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        var store = (ArchiveX.Infrastructure.Catalog.SqliteFileOperationStore)s.Store;
        store.BeforeFinishCommit = (_, _) => throw new SimulatedCrash();
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        store.BeforeFinishCommit = null;
        await s.RestartAsync();
        var dest = Path.Combine(s.B, "tek.pdf");
        var before = (await s.AllRowsAsync(plan.Id))[0];
        Log($"after crash: step {before.Step}, dest exists {File.Exists(dest)}, source exists {File.Exists(source)}");
        Assert.True(File.Exists(dest));

        File.Delete(source); // the user's own action in Explorer
        Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Log($"after roll back: {row.Outcome}/{row.OutcomeIssue}; dest exists {File.Exists(dest)}, source exists {File.Exists(source)}");
        Assert.True(File.Exists(dest) && FileOperationSetup.Hash(dest) == hash, "Roll back deleted the only remaining copy of the file.");
    }

    // Re-audit: the same question one step earlier. The copy is staged and verified (journal step Prepared) but not yet renamed;
    // the original disappears; Roll back. The verified staging file is then the only copy of the content.
    [Theory]
    [InlineData(FileOperationKind.Copy)]
    [InlineData(FileOperationKind.Move)]
    public async Task Roll_back_at_prepared_keeps_the_verified_staging_copy_when_the_original_is_gone(FileOperationKind kind)
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "tek2.pdf"), 300_000, 6);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(kind, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Hook = (_, _, p) =>
        {
            if (p == "prepared")
            {
                throw new SimulatedCrash();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();
        var before = (await s.AllRowsAsync(plan.Id))[0];
        var stagingFiles = Directory.GetFiles(s.B, ".axop-*", new EnumerationOptions { AttributesToSkip = 0 });
        Log($"after crash: step {before.Step}; staging files {stagingFiles.Length}; dest exists {File.Exists(Path.Combine(s.B, "tek2.pdf"))}");

        File.Delete(source);
        Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        var survivors = Directory.GetFiles(s.B, "*", new EnumerationOptions { AttributesToSkip = 0 }).Where(f => FileOperationSetup.Hash(f) == hash).ToList();
        Log($"after roll back: {row.Outcome}/{row.OutcomeIssue}: {row.Detail}; files in B with the content: {survivors.Count}; source exists {File.Exists(source)}");
        Assert.True(survivors.Count > 0, "Roll back deleted the only remaining (verified, staged) copy of the file.");
    }

    // Re-audit of CHECK2-023 through the planner (the fix is there, not in the template engine), with bypass attempts.
    [Theory]
    [InlineData("README", "{name}.cmd", null, "")]
    [InlineData("README", "{name}.CMD", null, "")]
    [InlineData("README", "{name}.ps1", null, "")]
    [InlineData("README", "{name}.lnk", null, "")]
    [InlineData("README", "{name}.scr", null, "")]
    [InlineData("README", "{name}.pif", null, "")]
    [InlineData("README", "{name}.jar", null, "")]
    [InlineData("README", "{name}.hta", null, "")]
    [InlineData("README", "{name}.url", null, "")]
    [InlineData("README", "{name}.msi", null, "")]
    [InlineData("README", "{name}.vbs", null, "")]
    [InlineData("README", "{name}.js", null, "")]
    [InlineData("README", "{name}.wsf", null, "")]
    [InlineData("README", "{name}.com", null, "")]
    [InlineData("README", "{name}.exe", null, "")]
    [InlineData("README", "{name}", "README", "README.bat")]
    [InlineData("README", "{name}.txt.cmd", null, "")]
    [InlineData("belge.txt", "{name}.cmd", null, "")]
    public async Task A_rename_plan_never_produces_an_executable_name(string file, string template, string? find, string replace)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var source = FileOperationSetup.Write(Path.Combine(s.A, file), 100, 3);
        await s.ScanAsync(s.SourceA);
        var (_, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Rename, await s.TargetsAsync(source))
        {
            Rename = new RenameSpec { Template = template, Find = find, Replace = replace },
        });
        var names = string.Join(", ", Directory.GetFiles(s.A).Select(Path.GetFileName));
        Log($"{file} + '{template}' find='{find}' -> row {rows[0].Outcome}/{rows[0].Issue}/{rows[0].OutcomeIssue}; on disk: {names}");
        string[] bad = [".cmd", ".bat", ".ps1", ".lnk", ".scr", ".pif", ".jar", ".hta", ".url", ".msi", ".vbs", ".js", ".wsf", ".com", ".exe"];
        Assert.DoesNotContain(Directory.GetFiles(s.A), f => bad.Contains(Path.GetExtension(f).ToLowerInvariant()));
    }

    // FILE_OPERATIONS §17: undo refuses a file "changed, moved or replaced after the operation". Content rewritten in place with the
    // size and write time restored is not detectable without a hash; this records what happens (rename back, content kept).
    [Fact]
    public async Task Undo_of_a_rename_after_an_in_place_edit_with_restored_timestamp_never_loses_the_newer_content()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var source = FileOperationSetup.Write(Path.Combine(s.A, "rapor.txt"), 5_000, 3);
        await s.ScanAsync(s.SourceA);
        var (plan, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Rename, await s.TargetsAsync(source))
        {
            Rename = new RenameSpec { Template = "yeni {name}" },
        });
        var renamed = Path.Combine(s.A, "yeni rapor.txt");
        Assert.True(File.Exists(renamed), rows[0].Outcome.ToString());
        var write = File.GetLastWriteTimeUtc(renamed);
        var edited = new byte[5_000];
        new Random(99).NextBytes(edited);
        using (var f = new FileStream(renamed, FileMode.Open, FileAccess.Write))
        {
            f.Write(edited);
        }

        File.SetLastWriteTimeUtc(renamed, write);
        var editedHash = FileOperationSetup.Hash(renamed);
        var (_, undoRows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Undo, []) { UndoOf = plan.Id });
        Log($"undo row: {undoRows[^1].Outcome}/{undoRows[^1].OutcomeIssue}");
        var now = File.Exists(source) ? source : renamed;
        Assert.Equal(editedHash, FileOperationSetup.Hash(now));
    }
}
