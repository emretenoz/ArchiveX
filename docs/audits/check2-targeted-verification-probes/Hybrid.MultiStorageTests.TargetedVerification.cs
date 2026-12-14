using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>Targeted verification probes for SR-01 / SR-02 / SR-03 (overlapping, nested, repeated relocations; id-less volumes).</summary>
public partial class MultiStorageTests
{
    private static async Task<List<string>> PathsAsync(Rig rig)
    {
        var paths = new List<string>();
        foreach (var i in (await rig.ItemsAsync()).Concat(await rig.ItemsAsync(trashed: true)))
        {
            paths.AddRange((await rig.Library.Catalog.GetLocationsAsync(i.Id, Ct)).Select(l => l.Path ?? string.Empty));
        }

        return paths;
    }

    private static async Task<(Guid ReportId, Guid TagId, Guid CollectionId, List<Guid> Ids)> TagAsync(Rig rig)
    {
        await rig.ScanAsync();
        var report = (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!;
        var tag = await rig.Library.Tags.CreateAsync("Önemli", null, Ct);
        await rig.Library.Tags.AssignAsync(tag.Id, [report.Id], Ct);
        var collection = await rig.Library.Collections.CreateAsync("İş", null, null, Ct);
        await rig.Library.Collections.AddItemsAsync(collection.Id, [report.Id], Ct);
        return (report.Id, tag.Id, collection.Id, (await rig.ItemsAsync()).Select(i => i.Id).OrderBy(i => i).ToList());
    }

    private static async Task AssertConsistentAsync(Rig rig, (Guid ReportId, Guid TagId, Guid CollectionId, List<Guid> Ids) before, string root, string what)
    {
        var items = await rig.ItemsAsync();
        var paths = await PathsAsync(rig);
        Say($"{what}: {items.Count} active; " + string.Join(" | ", paths.Select(p => p.Replace(rig.Library.Directory.Path, "<T>", StringComparison.OrdinalIgnoreCase))));
        Assert.Equal(before.Ids, items.Select(i => i.Id).OrderBy(i => i).ToList());                      // same item identities, no duplicates
        Assert.All(items, i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
        Assert.All(paths, p => Assert.True(File.Exists(p), "catalogued path does not exist on disk: " + p)); // every path is a real file
        Assert.All(paths, p => Assert.StartsWith(root + Path.DirectorySeparatorChar, p, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(await rig.Library.Tags.GetTagsForItemAsync(before.ReportId, Ct), t => t.Id == before.TagId);
        var inCollection = await rig.Library.Catalog.QueryItemsAsync(new ItemQuery { CollectionId = before.CollectionId, PageSize = 10 }, Ct);
        Assert.Equal(before.ReportId, Assert.Single(inCollection.Items).Id);
        Assert.Equal(1L, await IntegrityAsync(rig.Library));
    }

    // The files really moved into a new subfolder of the old root; the listed folder is pointed there, then back to the parent
    // after the files moved back, twice over. Every pass must end with real paths, the same ids and metadata, and a sound database.
    [Fact]
    public async Task Targeted_relocating_into_a_subfolder_and_back_to_the_parent_repeatedly_stays_consistent()
    {
        using var rig = await Rig.CreateAsync();
        var before = await TagAsync(rig);
        var root = rig.Root;
        var inner = Path.Combine(root, "Yeni yer");
        for (var round = 0; round < 2; round++)
        {
            // move everything into root\Yeni yer
            Directory.CreateDirectory(inner);
            foreach (var entry in Directory.GetFileSystemEntries(root).Where(e => !string.Equals(e, inner, StringComparison.OrdinalIgnoreCase)))
            {
                var target = Path.Combine(inner, Path.GetFileName(entry));
                if (Directory.Exists(entry)) { Directory.Move(entry, target); } else { File.Move(entry, target); }
            }

            await rig.Service.RelocateAsync(rig.Source.Id, inner, confirmedByUser: true, Ct);
            await rig.ScanAsync();
            await AssertConsistentAsync(rig, before, inner, $"round {round}: into the subfolder");

            // move everything back up and point the folder at the parent again
            foreach (var entry in Directory.GetFileSystemEntries(inner))
            {
                var target = Path.Combine(root, Path.GetFileName(entry));
                if (Directory.Exists(entry)) { Directory.Move(entry, target); } else { File.Move(entry, target); }
            }

            await rig.Service.RelocateAsync(rig.Source.Id, root, confirmedByUser: true, Ct);
            await rig.ScanAsync();
            Directory.Delete(inner);
            await AssertConsistentAsync(rig, before, root, $"round {round}: back to the parent");
        }
    }

    // A sibling whose name starts with the old root's name ("Arşiv" → "Arşiv 2"): not an overlap; must not be confused with one.
    [Fact]
    public async Task Targeted_relocating_to_a_sibling_with_a_common_name_prefix_is_exact()
    {
        using var rig = await Rig.CreateAsync();
        var before = await TagAsync(rig);
        var sibling = rig.Root + " 2";
        Directory.Move(rig.Root, sibling);
        await rig.Service.RelocateAsync(rig.Source.Id, sibling, confirmedByUser: false, Ct);
        await rig.ScanAsync();
        await AssertConsistentAsync(rig, before, sibling, "sibling with common prefix");
    }

    // Two relocations in a row without a scan in between (the first one's rewrite is still pending), the second into a subfolder.
    [Fact]
    public async Task Targeted_a_second_relocation_before_the_first_was_rewritten_stays_consistent()
    {
        using var rig = await Rig.CreateAsync();
        var before = await TagAsync(rig);
        var first = rig.Library.Directory.Combine("Birinci", "Arşiv");
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        Directory.Move(rig.Root, first);
        await rig.Service.RelocateAsync(rig.Source.Id, first, confirmedByUser: false, Ct); // rewrite pending, no scan
        var second = Path.Combine(first, "İç");
        Directory.CreateDirectory(second);
        foreach (var entry in Directory.GetFileSystemEntries(first).Where(e => !string.Equals(e, second, StringComparison.OrdinalIgnoreCase)))
        {
            var target = Path.Combine(second, Path.GetFileName(entry));
            if (Directory.Exists(entry)) { Directory.Move(entry, target); } else { File.Move(entry, target); }
        }

        await rig.Service.RelocateAsync(rig.Source.Id, second, confirmedByUser: true, Ct);
        await rig.ScanAsync();
        await AssertConsistentAsync(rig, before, second, "second relocation over a pending one");
    }

    // The rewrite of a pending, non-overlapping relocation is interrupted after one small batch; a later scan must finish it.
    [Fact]
    public async Task Targeted_an_interrupted_batched_rewrite_is_finished_by_the_next_scan()
    {
        using var rig = await Rig.CreateAsync();
        var before = await TagAsync(rig);
        var moved = rig.Library.Directory.Combine("Taşındı", "Arşiv");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        Directory.Move(rig.Root, moved);
        await rig.Service.RelocateAsync(rig.Source.Id, moved, confirmedByUser: false, Ct);
        var n = await rig.States.RelocateBatchAsync(rig.Source.Id, 1, Ct); // one row, then "the app is closed"
        Say($"rows rewritten before the interruption: {n}");
        await rig.ScanAsync();
        await AssertConsistentAsync(rig, before, moved, "after the interrupted rewrite and a scan");
    }

    // Volume without folder ids: Locate without confirmation is refused and changes nothing; Cancel = nothing; with confirmation it
    // works; and Restore while the storage is unavailable brings the folder back offline without adopting anything.
    [Fact]
    public async Task Targeted_on_a_volume_without_folder_ids_nothing_is_repointed_without_confirmation()
    {
        using var rig = await Rig.CreateAsync(register: false);
        rig.Storage.Override = path =>
        {
            var p = rig.Storage.RealProbeAsync(path).GetAwaiter().GetResult();
            return p with { Identity = p.Identity with { RootFileId = null } };
        };
        rig.Source = await rig.Sources.RegisterAsync(rig.Root, null, Ct);
        var removed = await TagAndRemoveAsync(rig);
        var other = rig.Library.Directory.Combine("Başka klasör");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "rapor.pdf"), "an unrelated report with the same name");

        // 1. Locate at the unrelated folder, not confirmed (the dialog's Cancel, or no dialog at all).
        var refused = await Record.ExceptionAsync(() => rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, other, confirmedByUser: false, Ct));
        Say("unconfirmed locate on an id-less volume: " + (refused is null ? "ACCEPTED" : refused.GetType().Name + ": " + refused.Message));
        Assert.NotNull(refused);
        Assert.True((await rig.CurrentAsync()).IsRemoved);
        Assert.Equal(rig.Root, (await rig.CurrentAsync()).RootPath);
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count);

        // 2. Even at the SAME folder under its old path: Restore works (path unchanged, nothing to prove).
        var back = await rig.Service.RestoreFromTrashAsync(removed.Ids, Ct);
        Say($"restore at the unchanged path: restored {back.Restored}");
        await rig.ScanAsync();
        await AssertBackAsync(rig, removed);
        Assert.Equal(rig.Root, (await rig.CurrentAsync()).RootPath);

        // 3. Remove again; storage unavailable; Restore brings it back offline, pointing where it was, adopting nothing.
        await RemoveFolderAsync(rig);
        rig.Storage.Override = _ => ScriptedStorageInspector.Absent();
        var offline = await rig.Service.RestoreFromTrashAsync(removed.Ids, Ct);
        Say($"restore with storage absent: restored {offline.Restored}; state {(await rig.CurrentAsync()).State}; root unchanged {(await rig.CurrentAsync()).RootPath == rig.Root}");
        Assert.Equal(rig.Root, (await rig.CurrentAsync()).RootPath);
        Assert.Equal(removed.Ids, (await rig.ItemsAsync()).Select(i => i.Id).OrderBy(i => i).ToList());
        Assert.All(await rig.ItemsAsync(), i => Assert.NotEqual(AvailabilityStatus.Available, i.Availability));

        // 4. Relocating the (now listed) folder to the unrelated folder without confirmation is refused too.
        rig.Storage.Override = path =>
        {
            var p = rig.Storage.RealProbeAsync(path).GetAwaiter().GetResult();
            return p with { Identity = p.Identity with { RootFileId = null } };
        };
        var relocate = await Record.ExceptionAsync(() => rig.Service.RelocateAsync(rig.Source.Id, other, confirmedByUser: false, Ct));
        Say("unconfirmed relocate of the listed folder on an id-less volume: " + (relocate is null ? "ACCEPTED" : relocate.GetType().Name + ": " + relocate.Message));
        Assert.NotNull(relocate);
        Assert.Equal(rig.Root, (await rig.CurrentAsync()).RootPath);
    }
}
