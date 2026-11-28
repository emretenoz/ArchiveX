using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Jobs;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 19 (ADR-143 … ADR-148): copy, move and Recycle Bin clean-up on real files in an isolated test directory, through the real
/// planner, store, executor and Windows primitives. Only the Recycle Bin itself is simulated (a folder of the test directory).
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class FileOperationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ no change without an approved plan

    [Fact]
    public async Task Planning_and_discarding_change_nothing_on_disk()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "rapor.pdf"), 5000, 1);
        FileOperationSetup.Write(Path.Combine(s.B, "rapor.pdf"), 10, 2);
        await s.ScanAsync(s.SourceA);
        string UserFiles() => string.Join("|", new[] { s.A, s.B, s.Outside }.Select(d => string.Join(";", FileLinks.Fingerprint(d))));
        var before = UserFiles();
        var targets = await s.TargetsAsync(a);

        foreach (var request in new[]
        {
            new FileOperationRequest(FileOperationKind.Copy, targets) { Destination = s.Outside },
            new FileOperationRequest(FileOperationKind.Move, targets) { Destination = s.B, Policy = ConflictPolicy.KeepBoth },
            new FileOperationRequest(FileOperationKind.Recycle, [new OperationTarget(targets[0].ItemId, (await s.Library.Catalog.GetLocationsAsync(targets[0].ItemId, Ct))[0].Id)]),
        })
        {
            var plan = await s.Service.PlanAsync(request, Ct);
            Assert.Equal(FileOperationState.Planned, (await s.Store.GetAsync(plan.Id, Ct))!.State);
            Assert.True(await s.Service.DiscardAsync(plan.Id, Ct));
        }

        Assert.Equal(before, UserFiles());
        Assert.Equal(0, s.Fs.Recycles);
    }

    [Fact]
    public async Task An_unapproved_or_discarded_plan_never_runs()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "x.bin"), 100, 1);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B }, Ct);

        var refused = await Assert.ThrowsAsync<JobFailedException>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        Assert.Equal("fileop.notapproved", refused.Code);
        Assert.True(File.Exists(a));
        Assert.True(await s.Service.DiscardAsync(plan.Id, Ct));
        Assert.False(await s.Store.ApproveAsync(plan.Id, Ct)); // a discarded plan cannot be approved later
        await Assert.ThrowsAsync<JobFailedException>(() => s.Executor.RunAsync(plan.Id, null, null, Ct));
        Assert.True(File.Exists(a));
        Assert.Empty(Directory.EnumerateFiles(s.B));
    }

    [Fact]
    public async Task Only_the_approved_rows_run_even_when_the_folder_changes_after_the_preview()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "eski.txt"), 100, 1);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(a)) { Destination = s.Outside }, Ct);
        var late = FileOperationSetup.Write(Path.Combine(s.A, "yeni.txt"), 100, 2); // appeared after the preview
        await s.ScanAsync(s.SourceA);

        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);
        Assert.Equal(1, counts.Succeeded);
        Assert.True(File.Exists(Path.Combine(s.Outside, "eski.txt")));
        Assert.False(File.Exists(Path.Combine(s.Outside, "yeni.txt")));
        Assert.True(File.Exists(late));
    }

    // ------------------------------------------------------------------ copy

    [Fact]
    public async Task Copy_verifies_keeps_the_original_and_adds_a_location_to_the_same_item_inside_a_source()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "Fotoğraflar", "çiçek İstanbul.jpg"), 3 * 1024 * 1024 + 17, 3);
        var originalWrite = File.GetLastWriteTimeUtc(a);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(a);
        var before = FileLinks.Fingerprint(s.A);

        var (plan, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, await s.TargetsAsync(a)) { Destination = s.B });

        Assert.True(counts.IsCompleteSuccess);
        var copy = Path.Combine(s.B, "çiçek İstanbul.jpg");
        Assert.Equal(FileOperationSetup.Hash(a), FileOperationSetup.Hash(copy));
        Assert.Equal(originalWrite, File.GetLastWriteTimeUtc(copy)); // write time travels with the content
        Assert.Equal(before, FileLinks.Fingerprint(s.A)); // the original is only read
        Assert.Equal(0, s.Fs.Recycles);
        FileOperationSetup.AssertNoStaging(s.Library.Directory.Path);

        // One item, two physical copies; a scan of the destination finds the copy already catalogued (no second item).
        var locations = await s.Library.Catalog.GetLocationsAsync(item.Id, Ct);
        Assert.Equal(2, locations.Count);
        await s.ScanAsync(s.SourceB);
        Assert.Equal(item.Id, (await s.ItemAtAsync(copy)).Id);
        Assert.Equal(1, (await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct)));
        Assert.Equal(FileOperationState.Finished, (await s.Store.GetAsync(plan.Id, Ct))!.State);
        Assert.Single(rows);
    }

    [Fact]
    public async Task Copy_outside_the_library_is_not_catalogued_and_a_managed_copy_is_exported_from_the_vault()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var original = FileOperationSetup.Write(s.Library.Directory.Combine("import", "sözleşme.pdf"), 40_000, 9);
        var imported = await s.Library.Get<Application.Storage.IManagedImporter>().ImportAsync(new Application.Storage.ImportRequest(original), null, Ct);
        var vaultRoot = await s.Library.Get<Application.Storage.IManagedStorageLocation>().GetRootAsync(Ct);
        var vaultBefore = FileLinks.Fingerprint(vaultRoot);

        var (_, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, [new OperationTarget(imported.Item.Id)]) { Destination = s.Outside });

        Assert.True(counts.IsCompleteSuccess, rows[0].Detail);
        var exported = Path.Combine(s.Outside, "sözleşme.pdf");
        Assert.Equal(FileOperationSetup.Hash(original), FileOperationSetup.Hash(exported));
        Assert.Equal(vaultBefore, FileLinks.Fingerprint(vaultRoot));
        Assert.Single(await s.Library.Catalog.GetLocationsAsync(imported.Item.Id, Ct)); // outside every source: not catalogued
    }

    // ------------------------------------------------------------------ move

    [Fact]
    public async Task Same_volume_move_is_one_rename_that_keeps_the_item_its_tags_collections_and_favorite()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "Belgeler", "ıslak zemin.png"), 70_000, 4);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(a);
        var tag = await s.Library.Tags.CreateAsync("Gezi", null, Ct);
        await s.Library.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        var collection = await s.Library.Collections.CreateAsync("Albüm", cancellationToken: Ct);
        await s.Library.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);
        await s.Library.Catalog.SetFavoriteAsync([item.Id], true, Ct);
        var fileId = s.Fs.Probe(a).FileId;
        var hash = FileOperationSetup.Hash(a);

        var (plan, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B });

        Assert.Equal(OperationItemAction.Rename, plan.Items[0].Action);
        Assert.True(counts.IsCompleteSuccess, rows[0].Detail);
        var moved = Path.Combine(s.B, "ıslak zemin.png");
        Assert.False(File.Exists(a));
        Assert.Equal(fileId, s.Fs.Probe(moved).FileId); // the same file, renamed — never copied and deleted
        Assert.Equal(hash, FileOperationSetup.Hash(moved));
        Assert.Equal(0, s.Fs.Recycles);

        var after = await s.ItemAtAsync(moved);
        Assert.Equal(item.Id, after.Id);
        Assert.True(after.IsFavorite);
        Assert.Contains(tag.Id, (await s.Library.Tags.GetTagsForItemAsync(item.Id, Ct)).Select(t => t.Id));
        Assert.Contains(collection.Id, (await s.Library.Collections.GetCollectionsForItemAsync(item.Id, Ct)).Select(c => c.Id));
        Assert.Null(await s.Library.Catalog.FindByPathAsync(a, Ct));
        var hits = await s.Library.Search.SearchAsync(new SearchRequest("zemin"), Ct);
        Assert.Contains(hits, h => h.Item.Id == item.Id);

        // Scans of both folders agree with the catalog: nothing missing, nothing new.
        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(s.SourceB);
        Assert.Equal(1, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        var location = Assert.Single(await s.Library.Catalog.GetLocationsAsync(item.Id, Ct));
        Assert.Equal(AvailabilityStatus.Available, location.Availability);
        Assert.Equal(s.SourceB.Id, location.SourceId);
    }

    [Fact]
    public async Task Cross_volume_move_copies_verifies_then_recycles_the_source_and_relocates_the_catalog_entry()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var a = FileOperationSetup.Write(Path.Combine(s.A, "video.mp4"), 5 * 1024 * 1024 + 3, 5);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(a);
        var hash = FileOperationSetup.Hash(a);

        var (plan, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B });

        Assert.Equal(OperationItemAction.CopyThenRecycle, plan.Items[0].Action);
        Assert.True(counts.IsCompleteSuccess, rows[0].Detail);
        var moved = Path.Combine(s.B, "video.mp4");
        Assert.Equal(hash, FileOperationSetup.Hash(moved));
        Assert.False(File.Exists(a));
        Assert.Equal([a], s.Fs.Recycled);
        Assert.Equal(["0:copying", "0:prepared", "0:committed", "0:source-removed"], s.HookLog);
        Assert.Equal(hash, rows[0].ContentHash);
        Assert.Equal(item.Id, (await s.ItemAtAsync(moved)).Id);
        var location = Assert.Single(await s.Library.Catalog.GetLocationsAsync(item.Id, Ct));
        Assert.Equal(moved, location.Path);
        FileOperationSetup.AssertNoStaging(s.Library.Directory.Path);
    }

    [Fact]
    public async Task Without_a_Recycle_Bin_a_cross_volume_move_keeps_the_original_and_says_so_in_the_preview()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        s.Fs.RecycleAvailable = false;
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.bin"), 2000, 6);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(a);

        var (plan, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B });

        Assert.Equal(OperationIssue.NoRecycleBin, plan.Items[0].Issue);
        OperationAssert.Outcome(rows[0], OperationItemOutcome.SourceKept, OperationIssue.NoRecycleBin);
        Assert.True(File.Exists(a)); // never a permanent delete instead
        Assert.Equal(FileOperationSetup.Hash(a), FileOperationSetup.Hash(Path.Combine(s.B, "a.bin")));
        Assert.Equal(2, (await s.Library.Catalog.GetLocationsAsync(item.Id, Ct)).Count);
    }

    [Fact]
    public async Task A_declined_permanent_delete_prompt_keeps_the_original()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        s.Fs.DeclineRecycle = true;
        var a = FileOperationSetup.Write(Path.Combine(s.A, "büyük.iso"), 3000, 7);
        await s.ScanAsync(s.SourceA);

        var (_, rows, _) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B });

        OperationAssert.Outcome(rows[0], OperationItemOutcome.SourceKept, OperationIssue.RecycleDeclined);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public async Task Move_destination_must_be_a_usable_registered_folder_and_never_the_library_data()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "x.txt"), 10, 1);
        await s.ScanAsync(s.SourceA);
        var targets = await s.TargetsAsync(a);
        var vault = await s.Library.Get<Application.Storage.IManagedStorageLocation>().GetRootAsync(Ct);
        Directory.CreateDirectory(vault);
        var link = s.Library.Directory.Combine("B-link");
        FileLinks.CreateJunction(link, s.B);

        async Task<PlanProblem> Refused(FileOperationRequest r) => (await Assert.ThrowsAsync<FileOperationPlanException>(() => s.Service.PlanAsync(r, Ct))).Problem;

        Assert.Equal(PlanProblem.DestinationNotInSource, await Refused(new(FileOperationKind.Move, targets) { Destination = s.Outside }));
        Assert.Equal(PlanProblem.DestinationInsideLibraryData, await Refused(new(FileOperationKind.Copy, targets) { Destination = vault }));
        Assert.Equal(PlanProblem.DestinationInsideLibraryData, await Refused(new(FileOperationKind.Copy, targets) { Destination = s.Library.Paths.Root }));
        Assert.Equal(PlanProblem.DestinationIsLink, await Refused(new(FileOperationKind.Copy, targets) { Destination = link }));
        Assert.Equal(PlanProblem.DestinationMissing, await Refused(new(FileOperationKind.Copy, targets) { Destination = s.Library.Directory.Combine("yok") }));
        Assert.Equal(PlanProblem.DestinationInvalid, await Refused(new(FileOperationKind.Copy, targets) { Destination = s.B + @"\CON" }));
        Assert.Equal(PlanProblem.DestinationInvalid, await Refused(new(FileOperationKind.Copy, targets) { Destination = s.B + @"\..\A" }));
        Assert.Equal(PlanProblem.DestinationRequired, await Refused(new(FileOperationKind.Copy, targets)));
        Assert.Equal(PlanProblem.NoTargets, await Refused(new(FileOperationKind.Copy, []) { Destination = s.B }));
        Assert.True(File.Exists(a));
    }

    // ------------------------------------------------------------------ conflicts

    [Fact]
    public async Task Conflicts_are_never_overwritten_skip_is_the_default_and_keep_both_picks_a_free_name()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a1 = FileOperationSetup.Write(Path.Combine(s.A, "Photo.JPG"), 100, 1);
        var a2 = FileOperationSetup.Write(Path.Combine(s.A, "alt", "photo.jpg"), 200, 2); // same name, different case, same batch
        var a3 = FileOperationSetup.Write(Path.Combine(s.A, "rapor.pdf"), 300, 3);
        var existing = FileOperationSetup.Write(Path.Combine(s.Outside, "rapor.pdf"), 400, 4); // already at the destination
        FileOperationSetup.Write(Path.Combine(s.Outside, "rapor (2).pdf"), 50, 5);
        await s.ScanAsync(s.SourceA);
        var existingHash = FileOperationSetup.Hash(existing);
        var targets = await s.TargetsAsync(a1, a2, a3);

        var skip = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Copy, targets) { Destination = s.Outside }, Ct);
        Assert.Equal([OperationItemAction.Copy, OperationItemAction.Skip, OperationItemAction.Skip], skip.Items.Select(i => i.Action));
        Assert.Equal([OperationIssue.None, OperationIssue.DuplicateTargetInBatch, OperationIssue.DestinationExists], skip.Items.Select(i => i.Issue));
        await s.Service.DiscardAsync(skip.Id, Ct);

        var (plan, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Copy, targets) { Destination = s.Outside, Policy = ConflictPolicy.KeepBoth });
        Assert.Equal(["Photo.JPG", "photo (2).jpg", "rapor (3).pdf"], plan.Items.Select(i => Path.GetFileName(i.DestinationPath!)));
        Assert.Equal([false, true, true], plan.Items.Select(i => i.Renamed));
        Assert.True(counts.IsCompleteSuccess);
        Assert.Equal(existingHash, FileOperationSetup.Hash(existing)); // untouched
        Assert.Equal(FileOperationSetup.Hash(a3), FileOperationSetup.Hash(Path.Combine(s.Outside, "rapor (3).pdf")));
        Assert.All(rows, r => Assert.Equal(OperationItemOutcome.Succeeded, r.Outcome));
    }

    [Fact]
    public async Task A_destination_that_appears_after_the_preview_is_skipped_not_overwritten()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 100, 1);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B }, Ct);
        var intruder = FileOperationSetup.Write(Path.Combine(s.B, "a.txt"), 7, 9); // another program wrote it meanwhile
        var intruderHash = FileOperationSetup.Hash(intruder);

        await s.Store.ApproveAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        OperationAssert.Outcome((await s.AllRowsAsync(plan.Id))[0], OperationItemOutcome.Skipped, OperationIssue.DestinationExists);
        Assert.True(File.Exists(a));
        Assert.Equal(intruderHash, FileOperationSetup.Hash(intruder));
    }

    [Fact]
    public async Task A_source_changed_after_the_preview_is_skipped()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 100, 1);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B }, Ct);
        File.AppendAllText(a, "changed");

        await s.Store.ApproveAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        OperationAssert.Outcome((await s.AllRowsAsync(plan.Id))[0], OperationItemOutcome.Skipped, OperationIssue.SourceChanged);
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(Path.Combine(s.B, "a.txt")));
        Assert.Equal(0, s.Fs.Recycles);
    }

    [Fact]
    public async Task A_source_replaced_by_a_link_is_skipped_and_the_link_target_is_never_touched()
    {
        // ADR-147: a catalogued file that became a link (here a junction, which needs no elevation) is never followed.
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 100, 1);
        var late = FileOperationSetup.Write(Path.Combine(s.A, "late.txt"), 100, 2);
        await s.ScanAsync(s.SourceA);
        var elsewhere = s.Library.Directory.Combine("elsewhere");
        FileOperationSetup.Write(Path.Combine(elsewhere, "inside.txt"), 50, 3);
        string Elsewhere() => string.Join(";", FileLinks.Fingerprint(elsewhere));
        var before = Elsewhere();
        var earlyTargets = await s.TargetsAsync(a);

        // Replaced before planning: the planner skips the row.
        File.Delete(a);
        FileLinks.CreateJunction(a, elsewhere);
        var early = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, earlyTargets) { Destination = s.B }, Ct);
        Assert.Equal(OperationItemAction.Skip, early.Items[0].Action);
        Assert.Equal(OperationIssue.SourceIsLink, early.Items[0].Issue);
        await s.Service.DiscardAsync(early.Id, Ct);
        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(late)) { Destination = s.B }, Ct);

        // Replaced after the preview: the executor's re-check refuses it.
        File.Delete(late);
        FileLinks.CreateJunction(late, elsewhere);
        await s.Store.ApproveAsync(plan.Id, Ct);
        await s.Executor.RunAsync(plan.Id, null, null, Ct);

        Assert.NotEqual(OperationItemOutcome.Succeeded, (await s.AllRowsAsync(plan.Id))[0].Outcome);
        Assert.Equal(before, Elsewhere());
        Assert.Empty(Directory.EnumerateFileSystemEntries(s.B));
        Assert.Equal(0, s.Fs.Recycles);
    }

    [Fact]
    public async Task A_catalogued_but_missing_path_at_the_destination_counts_as_taken()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 100, 1);
        var ghost = FileOperationSetup.Write(Path.Combine(s.B, "a.txt"), 5, 2);
        await s.ScanAsync(s.SourceA);
        await s.ScanAsync(s.SourceB);
        File.Delete(ghost);
        await s.ScanAsync(s.SourceB); // now catalogued as Missing at that path

        var plan = await s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = s.B }, Ct);
        Assert.Equal(OperationIssue.DestinationExists, plan.Items[0].Issue);
    }

    // ------------------------------------------------------------------ Unicode, Turkish names, long paths

    [Fact]
    public async Task Turkish_and_Unicode_names_and_paths_beyond_260_characters_copy_and_move()
    {
        using var s = await FileOperationSetup.CreateAsync(new FileOperationOptions { ForceCrossVolume = true });
        var deep = s.A;
        while (deep.Length < 300)
        {
            deep = Path.Combine(deep, "Çok uzun klasör adı ğüşıöç İIı");
        }

        var a = FileOperationSetup.Write(Path.Combine(deep, "Ağustos 2026 — özet 📷.txt"), 1234, 11);
        await s.ScanAsync(s.SourceA);
        var targetDir = Path.Combine(s.B, new string('ş', 120), new string('İ', 120));
        Directory.CreateDirectory(targetDir);

        var (_, rows, counts) = await s.RunAsync(new FileOperationRequest(FileOperationKind.Move, await s.TargetsAsync(a)) { Destination = targetDir });

        Assert.True(counts.IsCompleteSuccess, rows[0].Detail + rows[0].OutcomeIssue);
        Assert.True(File.Exists(Path.Combine(targetDir, "Ağustos 2026 — özet 📷.txt")));
        Assert.True(rows[0].DestinationPath!.Length > 260);
    }
}
