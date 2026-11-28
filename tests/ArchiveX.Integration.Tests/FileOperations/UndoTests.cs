using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Search;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 20 undo and redo (ADR-152) on real files: every undoable operation is performed, undone and verified (catalog state and
/// SHA-256 of every file), then redone. Undo is a new, previewed and approved plan; it re-checks identity and refuses rows whose file
/// changed, moved or whose old name was taken since — a partly undoable batch is reported as partial, never as complete. Operations
/// without a reversal path cannot be undone. Crashes during an undo resume or roll back from its journal like any operation.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class UndoTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SimulatedCrash : Exception
    {
    }

    private static FileOperationRequest Undo(Guid operationId) => new(FileOperationKind.Undo, []) { UndoOf = operationId };

    /// <summary>Everything a user can observe about the files and the catalog: path → (item id, display name, hash), plus tags.</summary>
    private static async Task<string> SnapshotAsync(FileOperationSetup s, params string[] folders)
    {
        var lines = new List<string>();
        foreach (var file in folders.SelectMany(f => Directory.GetFiles(f, "*", SearchOption.AllDirectories)).Order(StringComparer.Ordinal))
        {
            var item = await s.Library.Catalog.FindByPathAsync(file, Ct);
            var tags = item is null ? "" : string.Join(",", (await s.Library.Tags.GetTagsForItemAsync(item.Id, Ct)).Select(t => t.Name).Order(StringComparer.Ordinal));
            lines.Add($"{Path.GetRelativePath(s.Library.Directory.Path, file)}|{item?.Id}|{item?.DisplayName}|{FileOperationSetup.Hash(file)}|{tags}|{s.Fs.Probe(file).FileId}");
        }

        return string.Join("\n", lines);
    }

    [Fact]
    public async Task A_bulk_rename_is_undone_and_redone_with_catalog_state_and_hashes_verified()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(1, 5).Select(i => FileOperationSetup.Write(Path.Combine(s.A, "Tatil", $"IMG_{i:D4}.jpg"), 1000 + i, i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var tag = await s.Library.Tags.CreateAsync("Ege", null, Ct);
        await s.Library.Tags.AssignAsync(tag.Id, [(await s.ItemAtAsync(files[0])).Id], Ct);
        var before = await SnapshotAsync(s, s.A);

        var (rename, _, renamed) = await s.RunAsync(RenameTests.Rename(await s.TargetsAsync(files), "Bodrum {n:2}"));
        Assert.True(renamed.IsCompleteSuccess);
        var afterRename = await SnapshotAsync(s, s.A);
        Assert.NotEqual(before, afterRename);
        var record = (await s.Service.GetAsync(rename.Id, Ct))!;
        Assert.Equal(5, record.ReversibleRows);
        Assert.Equal(0, record.IrreversibleRows);

        var (undo, undoRows, undone) = await s.RunAsync(Undo(rename.Id));
        Assert.True(undone.IsCompleteSuccess, string.Join("; ", undoRows.Select(r => r.OutcomeIssue + " " + r.Detail)));
        Assert.Equal(before, await SnapshotAsync(s, s.A)); // paths, item ids, display names, hashes, tags and file ids as before
        Assert.Equal(rename.Id, undo.ReversesOperationId);
        Assert.Contains(await s.Library.Search.SearchAsync(new SearchRequest("IMG_0001"), Ct), h => h.Item.DisplayName == "IMG_0001.jpg");
        Assert.Equal(undo.Id, (await s.Service.GetAsync(rename.Id, Ct))!.ReversedById);

        // Redo is the undo of the undo.
        var (redo, _, redone) = await s.RunAsync(Undo(undo.Id));
        Assert.True(redone.IsCompleteSuccess);
        Assert.Equal(FileOperationKind.Undo, redo.ReversesKind);
        Assert.Equal(afterRename, await SnapshotAsync(s, s.A));

        // A scan agrees: no missing file, no new item.
        await s.ScanAsync(s.SourceA);
        Assert.Equal(5, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task A_same_volume_move_between_registered_folders_is_undone_and_redone()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "Belgeler", "sözleşme.pdf"), 40_000, 1);
        var b = FileOperationSetup.Write(Path.Combine(s.A, "Belgeler", "fatura.pdf"), 30_000, 2);
        await s.ScanAsync(s.SourceA);
        var before = await SnapshotAsync(s, s.A, s.B);

        var (move, _, moved) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a, b)) { Destination = s.B });
        Assert.True(moved.IsCompleteSuccess);
        var afterMove = await SnapshotAsync(s, s.A, s.B);

        var (_, _, undone) = await s.RunAsync(Undo(move.Id));
        Assert.True(undone.IsCompleteSuccess);
        Assert.Equal(before, await SnapshotAsync(s, s.A, s.B));
        var location = Assert.Single(await s.Library.Catalog.GetLocationsAsync((await s.ItemAtAsync(a)).Id, Ct));
        Assert.Equal(s.SourceA.Id, location.SourceId); // back in its own registered folder

        var undoId = (await s.Service.GetAsync(move.Id, Ct))!.ReversedById!.Value;
        Assert.True((await s.RunAsync(Undo(undoId))).Counts.IsCompleteSuccess);
        Assert.Equal(afterMove, await SnapshotAsync(s, s.A, s.B));
    }

    [Fact]
    public async Task Operations_without_a_reversal_path_cannot_be_undone()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 1000, 1);
        await s.ScanAsync(s.SourceA);
        var (copy, _, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(a)) { Destination = s.Outside });

        var refused = await Assert.ThrowsAsync<FileOperationPlanException>(() => s.Service.PlanAsync(Undo(copy.Id), Ct));
        Assert.Equal(PlanProblem.NotUndoable, refused.Problem);
        Assert.Equal(1, (await s.Service.GetAsync(copy.Id, Ct))!.IrreversibleRows);
        Assert.True(File.Exists(Path.Combine(s.Outside, "a.bin")));

        // A cross-volume move put the original in the Recycle Bin: its rows are listed as "cannot be undone"; nothing runs.
        using var x = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var f = FileOperationSetup.Write(Path.Combine(x.A, "video.mp4"), 3000, 2);
        await x.ScanAsync(x.SourceA);
        var (move, _, _) = await x.RunAsync(new FileOperationRequest(FileOperationKind.Move, await x.TargetsAsync(f)) { Destination = x.B });
        var plan = await x.Service.PlanAsync(Undo(move.Id), Ct);
        Assert.Equal(OperationIssue.NotUndoable, Assert.Single(plan.Items).Issue);
        Assert.Equal(OperationItemAction.Skip, plan.Items[0].Action);
        await x.Service.DiscardAsync(plan.Id, Ct);
        Assert.True(File.Exists(Path.Combine(x.B, "video.mp4")));
    }

    [Fact]
    public async Task Undo_refuses_files_changed_since_and_a_partial_undo_is_reported_as_partial()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(0, 100).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"belge {i:D3}.txt"), 100 + i, i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var (rename, _, _) = await s.RunAsync(RenameTests.Rename(await s.TargetsAsync(files), "rapor {n:3}", configure: x => x with { CounterStart = 0 }));
        string Renamed(int i) => Path.Combine(s.A, $"rapor {i:D3}.txt");
        string Old(int i) => Path.Combine(s.A, $"belge {i:D3}.txt");

        File.AppendAllText(Renamed(0), "newer work");                      // edited since the rename
        File.Delete(Renamed(1));
        FileOperationSetup.Write(Renamed(1), 101, 999);                     // replaced by another file with the same size
        File.SetLastWriteTimeUtc(Renamed(1), File.GetLastWriteTimeUtc(Renamed(2)));
        File.Move(Renamed(2), Path.Combine(s.A, "başka.txt"));              // moved away by another program
        var squatter = FileOperationSetup.Write(Old(3), 7, 7);              // its old name is taken now
        var squatterHash = FileOperationSetup.Hash(squatter);
        var edited = FileOperationSetup.Hash(Renamed(0));

        var plan = await s.Service.PlanAsync(Undo(rename.Id), Ct);
        var issues = plan.Items.Where(i => i.Action == OperationItemAction.Skip).ToDictionary(i => Path.GetFileName(i.SourcePath!), i => i.Issue);
        Assert.Equal(OperationIssue.ChangedSinceOperation, issues["rapor 000.txt"]);
        Assert.Equal(OperationIssue.ChangedSinceOperation, issues["rapor 001.txt"]);
        Assert.Equal(OperationIssue.ChangedSinceOperation, issues["rapor 002.txt"]);
        Assert.Equal(OperationIssue.DestinationExists, issues["rapor 003.txt"]);

        // One more change after the preview: undo re-checks at execution as well.
        File.AppendAllText(Renamed(4), "edited after the undo preview");
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);

        Assert.Equal(95, counts.Succeeded);
        Assert.Equal(5, counts.Skipped);
        Assert.False(counts.IsCompleteSuccess); // 95 undone and 5 refused is not "undone"
        Assert.Equal(edited, FileOperationSetup.Hash(Renamed(0)));         // newer data never overwritten or moved
        Assert.Equal(squatterHash, FileOperationSetup.Hash(squatter));
        Assert.True(File.Exists(Renamed(4)));
        for (var i = 5; i < 100; i++)
        {
            Assert.True(File.Exists(Old(i)), Old(i));
        }

        var record = (await s.Service.GetAsync(rename.Id, Ct))!;
        Assert.Equal(plan.Id, record.ReversedById);
        Assert.Equal(FileOperationState.Finished, record.ReversedByState);
    }

    [Fact]
    public async Task An_operation_is_undone_at_most_once_and_an_abandoned_undo_preview_makes_way()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 10, 1);
        await s.ScanAsync(s.SourceA);
        var (rename, _, _) = await s.RunAsync(RenameTests.Rename(await s.TargetsAsync(a), "b"));

        var abandoned = await s.Service.PlanAsync(Undo(rename.Id), Ct);   // preview closed without an answer (app closed)
        var plan = await s.Service.PlanAsync(Undo(rename.Id), Ct);        // a new preview replaces it
        Assert.Equal(FileOperationState.Discarded, (await s.Store.GetAsync(abandoned.Id, Ct))?.State ?? FileOperationState.Discarded);
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        var again = await Assert.ThrowsAsync<FileOperationPlanException>(() => s.Service.PlanAsync(Undo(rename.Id), Ct));
        Assert.Equal(PlanProblem.AlreadyUndone, again.Problem);
        Assert.True(File.Exists(a));

        // The database enforces it as well (schema 13 unique index): a second live undo cannot be stored.
        using var c = s.Library.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc, reverses_operation_id) VALUES ('x', 5, 0, 0, 0, 1, $r)";
        cmd.Parameters.AddWithValue("$r", rename.Id.ToString("D"));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => cmd.ExecuteNonQuery());
    }

    [Fact]
    public async Task Undo_history_survives_a_restart_and_an_unfinished_operation_is_not_undone()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 10, 1);
        var b = FileOperationSetup.Write(Path.Combine(s.A, "b.txt"), 11, 2);
        await s.ScanAsync(s.SourceA);
        var (rename, _, _) = await s.RunAsync(RenameTests.Rename(await s.TargetsAsync(a), "yeni-a"));
        var unfinished = await s.Service.PlanAsync(RenameTests.Rename(await s.TargetsAsync(b), "yeni-b"), Ct);

        await s.RestartAsync();

        var record = (await s.Service.GetAsync(rename.Id, Ct))!;
        Assert.Equal(1, record.ReversibleRows);
        Assert.Null(record.ReversedById);
        var notFinished = await Assert.ThrowsAsync<FileOperationPlanException>(() => s.Service.PlanAsync(Undo(unfinished.Id), Ct));
        Assert.Equal(PlanProblem.OperationNotFinished, notFinished.Problem);
        Assert.True((await s.RunAsync(Undo(rename.Id))).Counts.IsCompleteSuccess);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public async Task A_rename_chain_is_undone_from_its_end()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(1, 4).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"{i}.txt"), 10 + i, i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var before = await SnapshotAsync(s, s.A);
        var (rename, _, counts) = await s.RunAsync(RenameTests.Rename(await s.TargetsAsync(files), "{n}", configure: x => x with { CounterStart = 2 }));
        Assert.True(counts.IsCompleteSuccess);

        var (_, rows, undone) = await s.RunAsync(Undo(rename.Id));

        Assert.True(undone.IsCompleteSuccess, string.Join("; ", rows.Select(r => $"{Path.GetFileName(r.SourcePath)}:{r.OutcomeIssue}")));
        Assert.Equal(before, await SnapshotAsync(s, s.A));
    }

    [Theory]
    [InlineData("prepared", false)]
    [InlineData("source-removed", false)]
    [InlineData("prepared", true)]
    [InlineData("source-removed", true)]
    public async Task A_crash_during_an_undo_resumes_or_rolls_back_from_its_journal(string point, bool rollBack)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Enumerable.Range(1, 3).Select(i => FileOperationSetup.Write(Path.Combine(s.A, $"kayıt {i}.txt"), 50 + i, i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var hashes = files.Select(FileOperationSetup.Hash).Order(StringComparer.Ordinal).ToArray();
        var original = await SnapshotAsync(s, s.A);
        var (rename, _, _) = await s.RunAsync(RenameTests.Rename(await s.TargetsAsync(files), "arşiv {n}"));
        var renamed = await SnapshotAsync(s, s.A);

        var plan = await s.Service.PlanAsync(Undo(rename.Id), Ct);
        var last = plan.Items[^1];
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        s.Hook = (_, seq, p) =>
        {
            if (p == point && seq == last.Seq)
            {
                throw new SimulatedCrash();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();

        // Whatever the step: every file exists exactly once, under its old or its new name, with its content.
        Assert.Equal(hashes, Directory.GetFiles(s.A).Select(FileOperationSetup.Hash).Order(StringComparer.Ordinal));
        if (rollBack)
        {
            Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        }

        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        Assert.Equal(FileOperationState.Finished, (await s.Store.GetAsync(plan.Id, Ct))!.State);
        var rows = await s.AllRowsAsync(plan.Id);
        if (!rollBack)
        {
            Assert.All(rows, r => OperationAssert.Outcome(r, OperationItemOutcome.Succeeded));
            Assert.Equal(original, await SnapshotAsync(s, s.A));
        }
        else
        {
            // The three renames share one group commit (ADR-145), so none of them was finished when the process stopped: the
            // roll-back renames every one that happened back (identity-checked) and the state before the undo returns.
            Assert.All(rows, r => Assert.Contains(r.Outcome, new[] { OperationItemOutcome.NotStarted, OperationItemOutcome.RolledBack }));
            Assert.Equal(renamed, await SnapshotAsync(s, s.A));
        }

        // Catalog and disk agree in every case, and a scan finds nothing missing and nothing new.
        foreach (var file in Directory.GetFiles(s.A))
        {
            Assert.NotNull(await s.Library.Catalog.FindByPathAsync(file, Ct));
        }

        await s.ScanAsync(s.SourceA);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Theory]
    [InlineData("prepared")]
    [InlineData("source-removed")]
    public async Task A_crash_during_a_case_only_rename_rolls_back_to_the_old_name(string point)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "harf.txt"), 30, 1);
        await s.ScanAsync(s.SourceA);
        var id = s.Fs.Probe(a).FileId;
        var plan = await s.Service.PlanAsync(RenameTests.Rename(await s.TargetsAsync(a), "{name}", configure: x => x with { Case = NameCase.Upper }), Ct);
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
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
        Assert.Equal(point == "prepared" ? "harf.txt" : "HARF.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(s.A))));
        Assert.True(await s.Store.RequestRollbackAsync(plan.Id, Ct));
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        // Both names reach one file, so the roll-back puts the old name back through the file's handle in either case.
        OperationAssert.Outcome(Assert.Single(await s.AllRowsAsync(plan.Id)), OperationItemOutcome.RolledBack);
        Assert.Equal("harf.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(s.A))));
        Assert.Equal(id, s.Fs.Probe(a).FileId);
        Assert.Equal("harf.txt", (await s.ItemAtAsync(a)).DisplayName);
    }

    [Fact]
    public async Task A_crash_during_a_case_only_rename_resumes_to_the_new_name()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "harf.txt"), 30, 1);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(RenameTests.Rename(await s.TargetsAsync(a), "{name}", configure: x => x with { Case = NameCase.Upper }), Ct);
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        s.Hook = (_, _, p) => throw new SimulatedCrash();
        await Assert.ThrowsAsync<SimulatedCrash>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        s.Hook = null;
        await s.RestartAsync();

        Assert.True((await s.Executor.RunAsync(plan.Id, null, null, Ct)).IsCompleteSuccess);
        Assert.Equal("HARF.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(s.A))));
        Assert.Equal("HARF.txt", (await s.ItemAtAsync(Path.Combine(s.A, "HARF.txt"))).DisplayName);
    }
}
