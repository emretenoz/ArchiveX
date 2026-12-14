using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>Regression tests from the Check #2 audit probes (CHECK2-004, 005, 032). Originals: docs/audits/check2-probes.</summary>
[Collection(FileOperationTestGroup.Name)]
public class Check2RegressionTests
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

    // CHECK2-032 adjacent variants: with the original in place and unchanged, roll-back still removes ArchiveX's own copy (behaviour kept);
    // with the original rewritten after the copy, the copy (the only one with the earlier content) is kept.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Roll_back_of_an_interrupted_copy_removes_the_copy_only_when_the_original_is_unchanged(bool changeOriginal)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var source = FileOperationSetup.Write(Path.Combine(s.A, "iki.pdf"), 200_000, 8);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        var store = (ArchiveX.Infrastructure.Catalog.SqliteFileOperationStore)s.Store;
        store.BeforeFinishCommit = (_, _) => throw new SimulatedCrash();
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        store.BeforeFinishCommit = null;
        await s.RestartAsync();
        var dest = Path.Combine(s.B, "iki.pdf");
        Assert.True(File.Exists(dest));
        if (changeOriginal)
        {
            FileOperationSetup.Write(source, 210_000, 9);
        }

        Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Log($"after roll back: {row.Outcome}/{row.OutcomeIssue} {row.Detail}");
        Assert.True(File.Exists(source));
        if (changeOriginal)
        {
            Assert.True(File.Exists(dest) && FileOperationSetup.Hash(dest) == hash, "The only copy of the earlier content was deleted.");
            Assert.Equal(OperationItemOutcome.Succeeded, row.Outcome);
        }
        else
        {
            Assert.False(File.Exists(dest));
            Assert.Equal(OperationItemOutcome.RolledBack, row.Outcome);
        }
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
    // CHECK2-023: a rename template never gives a file a program or script type it did not have; other renames of the batch go ahead.
    [Theory]
    [InlineData("README", "{name}.cmd")]
    [InlineData("Makefile", "{name}.ps1")]
    public async Task A_rename_cannot_turn_a_file_into_a_script(string fileName, string template)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var risky = FileOperationSetup.Write(Path.Combine(s.A, fileName), 1_000, 4);
        var keepsCmd = FileOperationSetup.Write(Path.Combine(s.A, "kur.cmd"), 1_000, 5); // already a script: renaming it is not refused
        await s.ScanAsync(s.SourceA);

        var (plan, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Rename, await s.TargetsAsync(risky, keepsCmd))
        {
            Rename = new RenameSpec { Template = "yeni " + template },
        });

        var refused = plan.Items.Single(i => i.SourcePath == risky);
        Assert.Equal(OperationIssue.ExecutableExtension, refused.Issue);
        Assert.True(File.Exists(risky));
        Assert.DoesNotContain(Directory.GetFiles(s.A, "yeni *" + Path.GetExtension(template)), f => !f.Contains("kur", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Outcome == OperationItemOutcome.Succeeded); // kur.cmd was renamed
    }
    // CHECK2-006: a downloaded file imported into the vault keeps its Internet zone as metadata (the blob has no stream); a copy taken out
    // of the vault is marked again. A vault item imported without a zone gets none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_out_of_the_vault_carries_the_recorded_mark_of_the_web(bool downloaded)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var original = FileOperationSetup.Write(s.Library.Directory.Combine("import", "fatura.pdf"), 30_000, 12);
        if (downloaded)
        {
            Assert.True(ZoneIdentifier.Write(original, ZoneIdentifier.Internet));
        }

        var imported = await s.Library.Get<IManagedImporter>().ImportAsync(new ImportRequest(original), null, Ct);
        var (_, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, [new OperationTarget(imported.Item.Id)]) { Destination = s.Outside });

        Assert.True(counts.IsCompleteSuccess, rows[0].Detail);
        var exported = Path.Combine(s.Outside, "fatura.pdf");
        Assert.Equal(downloaded ? ZoneIdentifier.Internet : null, ZoneIdentifier.Read(exported));
    }
    // CHECK2-032 for a move: the original rewritten after its copy was committed; roll-back keeps both and reports "original kept".
    [Fact]
    public async Task Roll_back_of_an_interrupted_move_keeps_the_copy_when_the_original_changed()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "taşı.pdf"), 200_000, 31);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        await s.Store.ApproveAsync(plan.Id, Ct);
        s.Hook = (_, _, p) =>
        {
            if (p == "committed")
            {
                throw new SimulatedCrash();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();
        FileOperationSetup.Write(source, 210_000, 32); // the user edits the original before deciding

        Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        var dest = Path.Combine(s.B, "taşı.pdf");
        Assert.True(File.Exists(source));
        Assert.True(File.Exists(dest) && FileOperationSetup.Hash(dest) == hash, "The only copy of the earlier content was deleted.");
        Assert.Equal(OperationItemOutcome.SourceKept, row.Outcome);
    }
    // CHECK2-034: an operation approved without a recorded job (failure between the three transactions) can be resumed, or discarded
    // while nothing of it has started; with a queued job it cannot be discarded.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approved_operation_without_a_job_can_be_resumed_or_discarded(bool resume)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var source = FileOperationSetup.Write(Path.Combine(s.A, "yarım.pdf"), 50_000, 41);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct)); // approved, then the process "fails" before the job is enqueued
        Assert.Null((await s.Store.GetAsync(plan.Id, Ct))!.JobId);

        if (resume)
        {
            Assert.True(await s.Service.ResumeAsync(plan.Id, Ct));
            var jobId = (await s.Store.GetAsync(plan.Id, Ct))!.JobId;
            Assert.NotNull(jobId);
            Assert.False(await s.Service.DiscardAsync(plan.Id, Ct)); // a queued job exists: not discardable
            await s.Service.ResumeAsync(plan.Id, Ct); // asking again does not queue a second job (dedup)
            Assert.Single(await s.Library.Get<IJobStore>().ListAsync(new JobListQuery { Kind = ArchiveX.Domain.Jobs.JobKind.FileOperation }, Ct));
        }
        else
        {
            Assert.True(await s.Service.DiscardAsync(plan.Id, Ct));
            Assert.Equal(FileOperationState.Discarded, (await s.Store.GetAsync(plan.Id, Ct))!.State);
        }

        Assert.True(File.Exists(source));
    }
    // CHECK2-025 follow-up (independent review, round 2): on a volume without file ids a cross-volume move still completes — the copy is
    // recognized by its verified SHA-256 — and the original goes to the (simulated) Recycle Bin only after that.
    [Fact]
    public async Task A_cross_volume_move_completes_on_a_volume_without_file_ids()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var source = FileOperationSetup.Write(Path.Combine(s.A, "fat.pdf"), 120_000, 51);
        await s.ScanAsync(s.SourceA);
        var hash = FileOperationSetup.Hash(source);
        s.Fs.NoFileIds = true;

        var (_, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(source)) { Destination = s.B });

        Assert.True(counts.IsCompleteSuccess, rows[0].Outcome + "/" + rows[0].OutcomeIssue + " " + rows[0].Detail);
        var dest = Path.Combine(s.B, "fat.pdf");
        Assert.Equal(hash, FileOperationSetup.Hash(dest));
        Assert.False(File.Exists(source));
        Assert.Equal(1, s.Fs.Recycles);
    }

    // CHECK2-025 follow-up: without file ids, a different file now at the destination is never taken for the committed copy.
    [Fact]
    public async Task Without_file_ids_a_foreign_file_at_the_destination_is_not_taken_for_the_copy()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var source = FileOperationSetup.Write(Path.Combine(s.A, "yabancı.pdf"), 80_000, 52);
        await s.ScanAsync(s.SourceA);
        s.Fs.NoFileIds = true;
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(source)) { Destination = s.B }, Ct);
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
        s.Fs.NoFileIds = true;
        foreach (var staging in Directory.GetFiles(s.B, "*", SearchOption.AllDirectories))
        {
            File.Delete(staging); // the staging copy vanished…
        }

        var dest = Path.Combine(s.B, "yabancı.pdf");
        FileOperationSetup.Write(dest, 80_000, 99); // …and another file of the same size took the name

        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var row = (await s.AllRowsAsync(plan.Id))[0];
        Assert.NotEqual(OperationItemOutcome.Succeeded, row.Outcome);
        Assert.Null(await s.Library.Catalog.FindByPathAsync(dest, Ct)); // not catalogued as a copy of the source
    }
}
