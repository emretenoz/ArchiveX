using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>
/// Check #2 final re-audit, RA-01 (docs/audits/CHECK_2_FINAL_REAUDIT.md §5): items of a removed folder must never be stranded in Trash
/// when the folder was renamed, moved, disconnected or now answers on another drive. Each path back keeps the items' identity (ids),
/// tags and collections, and never creates a second copy of an item.
/// </summary>
public partial class MultiStorageTests
{
    private sealed record Removed(IReadOnlyList<Guid> Ids, Guid ReportId, Guid TagId, Guid CollectionId);

    /// <summary>Scans, tags and collects rapor.pdf, removes the folder with its items, and returns what must come back.</summary>
    private static async Task<Removed> TagAndRemoveAsync(Rig rig)
    {
        await rig.ScanAsync();
        var report = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!;
        var tag = await rig.Library.Tags.CreateAsync("Önemli", null, Ct);
        await rig.Library.Tags.AssignAsync(tag.Id, [report.Id], Ct);
        var collection = await rig.Library.Collections.CreateAsync("İş", null, null, Ct);
        await rig.Library.Collections.AddItemsAsync(collection.Id, [report.Id], Ct);
        await RemoveFolderAsync(rig);
        var ids = (await rig.ItemsAsync(trashed: true)).Select(i => i.Id).OrderBy(i => i).ToList();
        Assert.Equal(4, ids.Count);
        Assert.Empty(await rig.ItemsAsync());
        return new Removed(ids, report.Id, tag.Id, collection.Id);
    }

    /// <summary>Every item is back (same ids, nothing left in Trash, no duplicates) with its tag and collection.</summary>
    private static async Task AssertBackAsync(Rig rig, Removed removed)
    {
        Assert.Empty(await rig.ItemsAsync(trashed: true));
        Assert.Equal(removed.Ids, (await rig.ItemsAsync()).Select(i => i.Id).OrderBy(i => i).ToList());
        Assert.Contains(await rig.Library.Tags.GetTagsForItemAsync(removed.ReportId, Ct), t => t.Id == removed.TagId);
        var inCollection = await rig.Library.Catalog.QueryItemsAsync(new ItemQuery { CollectionId = removed.CollectionId, PageSize = 10 }, Ct);
        Assert.Equal(removed.ReportId, Assert.Single(inCollection.Items).Id);
        Assert.Equal(1L, await IntegrityAsync(rig.Library));
    }

    private static void CopyTree(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        }

        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            File.Copy(file, target);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
        }
    }

    // The re-audit's probe (check2-reaudit-probes/MultiStorageTests.TrashDeadEnd.snippet.cs), unchanged except for its name.
    [Fact]
    public async Task Reaudit_items_of_a_removed_folder_that_was_renamed_can_still_be_brought_back()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        await RemoveFolderAsync(rig);
        var ids = (await rig.ItemsAsync(trashed: true)).Select(i => i.Id).ToList();
        var renamed = rig.Root + " yeni";
        Directory.Move(rig.Root, renamed);
        var log = TestContext.Current.TestOutputHelper!;

        string addNew, addOld;
        try { var s = await rig.Sources.RegisterAsync(renamed, null, Ct); addNew = "registered, id same as old: " + (s.Id == rig.Source.Id); }
        catch (Exception ex) { addNew = ex.GetType().Name + ": " + ex.Message; }
        try { await rig.Sources.RegisterAsync(rig.Root, null, Ct); addOld = "registered"; }
        catch (Exception ex) { addOld = ex.GetType().Name + ": " + ex.Message; }
        var restore = await rig.Library.Catalog.RestoreFromTrashAsync(ids, Ct);
        log.WriteLine("add renamed folder: " + addNew);
        log.WriteLine("add old (now missing) path: " + addOld);
        log.WriteLine($"restore from Trash: restored {restore.Restored}, folders to add again: {string.Join("; ", restore.FoldersToAddAgain)}");
        log.WriteLine($"still trashed: {(await rig.ItemsAsync(trashed: true)).Count}; active: {(await rig.ItemsAsync()).Count}; listed sources: {(await rig.Sources.ListAsync(Ct)).Count}");
        Assert.Empty(await rig.ItemsAsync(trashed: true));
    }

    // RA-01, the common case: the user renamed (or moved, on the same drive) the folder and adds it under its new path. Its identity
    // (volume serial and folder file id) is the removed folder's, so the removed registration is adopted and re-pointed.
    [Theory]
    [InlineData("renamed")]
    [InlineData("moved")]
    public async Task Adding_a_removed_folder_again_under_its_new_path_adopts_it_with_its_items(string how)
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var target = how == "renamed" ? rig.Root + " yeni" : rig.Library.Directory.Combine("Taşındı", "Arşiv");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(rig.Root, target);

        var adopted = await rig.Sources.RegisterAsync(target, null, Ct);

        Assert.Equal(rig.Source.Id, adopted.Id);
        Assert.Equal(target, adopted.RootPath);
        Assert.Single(await rig.Sources.ListAsync(Ct));
        await rig.ScanAsync(); // rewrites the catalogued paths to the new root, then reconciles
        await AssertBackAsync(rig, removed);
        var report = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(target, "rapor.pdf"), Ct))!;
        Assert.Equal(removed.ReportId, report.Id);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
    }

    // RA-01: Restore from Trash itself is a way back, whatever happened to the folder. The folder registration returns (listed under
    // Referenced Folders in the state its path is in), its items return with it, and the folder can then be located.
    [Theory]
    [InlineData("renamed", SourceState.FolderMissing, AvailabilityStatus.Missing)]
    [InlineData("disconnected", SourceState.Offline, AvailabilityStatus.Offline)]
    [InlineData("untouched", SourceState.Available, AvailabilityStatus.Available)]
    public async Task Restoring_items_of_a_removed_folder_brings_the_folder_back_in_the_state_its_path_is_in(string how, SourceState state, AvailabilityStatus availability)
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var renamed = rig.Root + " yeni";
        if (how == "renamed")
        {
            Directory.Move(rig.Root, renamed);
        }
        else if (how == "disconnected")
        {
            rig.Storage.Override = _ => ScriptedStorageInspector.Absent();
        }

        var report = await rig.Service.RestoreFromTrashAsync([removed.ReportId], Ct);

        var folder = Assert.Single(report.Folders);
        Assert.Equal(rig.Source.Id, folder.SourceId);
        Assert.Equal(4, folder.ItemsBack); // the whole folder comes back, not only the selected item
        Assert.Equal(state, folder.State);
        Assert.Equal(4, report.Restored);
        Assert.Equal(state, (await rig.CurrentAsync()).State);
        Assert.False((await rig.CurrentAsync()).IsRemoved);
        await AssertBackAsync(rig, removed);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(availability, i.Availability));

        // And then the folder is located (or reconnected): everything is Available again, under the same ids.
        if (how == "renamed")
        {
            await rig.Service.RelocateAsync(rig.Source.Id, renamed, confirmedByUser: false, Ct);
        }
        else if (how == "disconnected")
        {
            rig.Storage.Override = null;
            await rig.Service.CheckAsync(rig.Source.Id, false, Ct);
        }

        await rig.ScanAsync();
        await AssertBackAsync(rig, removed);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
    }

    // RA-01: the folder now lives on another drive (copied there, the old drive replaced or reformatted). Its identity cannot be
    // verified, so the user confirms; the removed registration is re-pointed and its items keep their ids, tags and collections.
    [Fact]
    public async Task Reattaching_a_removed_folder_to_a_copy_elsewhere_needs_confirmation_and_keeps_item_identity()
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var copy = rig.Library.Directory.Combine("Yeni disk", "Arşiv");
        CopyTree(rig.Root, copy);
        Directory.Delete(rig.Root, recursive: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, copy, confirmedByUser: false, Ct));
        Assert.True((await rig.CurrentAsync()).IsRemoved); // nothing changed without the user's confirmation
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count);

        var report = await rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, copy, confirmedByUser: true, Ct);

        Assert.Equal(4, report.Restored);
        Assert.Equal(copy, (await rig.CurrentAsync()).RootPath);
        await rig.ScanAsync();
        await AssertBackAsync(rig, removed);
        Assert.Equal(removed.ReportId, (await rig.Library.Catalog.FindByPathAsync(Path.Combine(copy, "rapor.pdf"), Ct))!.Id);
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
    }

    // RA-01: a folder inside (or around) a removed folder is still refused — two registrations must never share files — but the message
    // names the way back (Restore in Trash, then locate the folder) instead of only the conflict.
    [Fact]
    public async Task A_folder_overlapping_a_removed_folder_is_refused_with_the_way_back_in_the_message()
    {
        using var rig = await Rig.CreateAsync();
        await TagAndRemoveAsync(rig);

        var error = await Assert.ThrowsAsync<CatalogConflictException>(() => rig.Sources.RegisterAsync(Path.Combine(rig.Root, "Fotoğraflar"), null, Ct));

        Assert.Contains(rig.Root, error.Message, StringComparison.Ordinal);
        Assert.Contains("Trash", error.Message, StringComparison.Ordinal);
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count);
    }
}
