using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>
/// Safety re-audit (docs/audits/CHECK_2_SAFETY_REAUDIT.md) SR-01, SR-02 and SR-03: relocation between overlapping roots ends after one
/// pass and maps every path exactly once; a relocation started while an earlier rewrite is pending strands nothing; a folder without a
/// folder id is never taken for another without the user; a refused reattach changes nothing.
/// </summary>
public partial class MultiStorageTests
{
    private static async Task<List<string>> AllPathsAsync(Rig rig)
    {
        var paths = new List<string>();
        foreach (var i in (await rig.ItemsAsync()).Concat(await rig.ItemsAsync(trashed: true)))
        {
            paths.AddRange((await rig.Library.Catalog.GetLocationsAsync(i.Id, Ct)).Select(l => l.Path ?? string.Empty));
        }

        return paths.Order(StringComparer.Ordinal).ToList();
    }

    private static async Task<int> DrainRelocationAsync(Rig rig)
    {
        for (var round = 0; round < 20; round++)
        {
            if (await rig.States.RelocateBatchAsync(rig.Source.Id, 100, Ct) == 0)
            {
                return round;
            }
        }

        throw new Xunit.Sdk.XunitException("The path rewrite did not terminate.");
    }

    /// <summary>Moves everything in <paramref name="root"/> into its new subfolder <paramref name="name"/> (the user's reorganisation).</summary>
    private static string MoveContentIntoSubfolder(string root, string name)
    {
        var temp = root + ".tmp";
        Directory.Move(root, temp);
        Directory.CreateDirectory(root);
        var sub = Path.Combine(root, name);
        Directory.Move(temp, sub);
        return sub;
    }

    // SR-02, the ordinary case behind the re-audit's probe: the folder was removed, then its files were moved into a new subfolder
    // of it, and the user locates it there. One rewrite, before any scan; every item back at its real file with its tag.
    [Fact]
    public async Task SR02_locating_a_removed_folder_in_its_own_new_subfolder_rewrites_each_path_once()
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var before = await AllPathsAsync(rig);
        var sub = MoveContentIntoSubfolder(rig.Root, "Fotoğraflar"); // same name as an existing subfolder: Fotoğraflar\Fotoğraflar\tatil.jpg is real
        await rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, sub, confirmedByUser: true, Ct);

        Assert.Equal(0, await DrainRelocationAsync(rig)); // nothing left for the batches: the overlapping rewrite was done at once
        var expected = before.Select(p => Path.Combine(sub, Path.GetRelativePath(rig.Root, p))).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, await AllPathsAsync(rig));
        Assert.All(expected, p => Assert.True(File.Exists(p), p));

        await rig.ScanAsync();
        await AssertBackAsync(rig, removed);
        Assert.Equal(expected, await AllPathsAsync(rig));
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
    }

    // SR-02 through Referenced Folders (a listed folder pointed at its own subfolder), and twice in a row.
    [Fact]
    public async Task SR02_pointing_a_listed_folder_at_its_own_subfolder_terminates_and_maps_once()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var ids = (await rig.ItemsAsync()).Select(i => i.Id).Order().ToList();
        var before = await AllPathsAsync(rig);
        var sub = MoveContentIntoSubfolder(rig.Root, "Yeni");
        await rig.Service.RelocateAsync(rig.Source.Id, sub, confirmedByUser: true, Ct);
        Assert.Equal(0, await DrainRelocationAsync(rig));
        var sub2 = MoveContentIntoSubfolder(sub, "Daha");
        await rig.Service.RelocateAsync(rig.Source.Id, sub2, confirmedByUser: true, Ct);
        Assert.Equal(0, await DrainRelocationAsync(rig));

        var expected = before.Select(p => Path.Combine(sub2, Path.GetRelativePath(rig.Root, p))).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, await AllPathsAsync(rig));
        await rig.ScanAsync();
        Assert.Equal(ids, (await rig.ItemsAsync()).Select(i => i.Id).Order().ToList());
        Assert.All(await rig.ItemsAsync(), i => Assert.Equal(AvailabilityStatus.Available, i.Availability));
        Assert.Equal(1L, await IntegrityAsync(rig.Library));
    }

    // SR-02 in the other direction: the folder's files moved up into its parent, which also holds a subfolder of the same name as the
    // folder. Batches would strip the prefix twice from İç\İç\b.txt; one pass maps it to Dış\İç\b.txt.
    [Fact]
    public async Task SR02_pointing_a_folder_at_its_parent_strips_the_prefix_once()
    {
        using var rig = await Rig.CreateAsync(register: false);
        var outer = rig.Library.Directory.Combine("Dış");
        var inner = Path.Combine(outer, "İç");
        HybridFixture.WriteFile(Path.Combine(inner, "a.txt"), 100, 11);
        HybridFixture.WriteFile(Path.Combine(inner, "İç", "b.txt"), 200, 12);
        rig.Source = await rig.Sources.RegisterAsync(inner, null, Ct);
        await rig.ScanAsync();
        var ids = (await rig.ItemsAsync()).Select(i => i.Id).Order().ToList();

        var temp = outer + ".tmp";
        Directory.Move(inner, temp);
        File.Move(Path.Combine(temp, "a.txt"), Path.Combine(outer, "a.txt"));
        Directory.Move(Path.Combine(temp, "İç"), inner);
        Directory.Delete(temp);
        await rig.Service.RelocateAsync(rig.Source.Id, outer, confirmedByUser: true, Ct);
        Assert.Equal(0, await DrainRelocationAsync(rig));

        var expected = new[] { Path.Combine(outer, "a.txt"), Path.Combine(outer, "İç", "b.txt") }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, await AllPathsAsync(rig));
        await rig.ScanAsync();
        Assert.Equal(ids, (await rig.ItemsAsync()).Select(i => i.Id).Order().ToList());
        Assert.Equal(expected, await AllPathsAsync(rig));
    }

    // SR-02 (found while fixing it): a second relocation while the first rewrite is still pending kept the first old root as
    // relocating_from, so rows already rewritten to the intermediate root were stranded there for good.
    [Fact]
    public async Task SR02_relocating_again_while_a_rewrite_is_pending_strands_no_path()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        var before = await AllPathsAsync(rig);
        var second = rig.Library.Directory.Combine("İkinci");
        var third = rig.Library.Directory.Combine("Üçüncü");
        CopyTree(rig.Root, second);
        await rig.Service.RelocateAsync(rig.Source.Id, second, confirmedByUser: true, Ct);
        Assert.Equal(1, await rig.States.RelocateBatchAsync(rig.Source.Id, 1, Ct)); // one row rewritten, three still pending
        CopyTree(rig.Root, third);
        await rig.Service.RelocateAsync(rig.Source.Id, third, confirmedByUser: true, Ct);
        await DrainRelocationAsync(rig);

        var expected = before.Select(p => Path.Combine(third, Path.GetRelativePath(rig.Root, p))).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, await AllPathsAsync(rig));
    }

    // SR-01 on the Locate path: without folder ids a folder elsewhere on the same volume is not "verified"; it needs the user.
    [Fact]
    public async Task SR01_locating_on_a_volume_without_folder_ids_needs_confirmation_and_changes_nothing_without_it()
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
        File.WriteAllText(Path.Combine(other, "rapor.pdf"), "unrelated");

        var check = await rig.Service.CheckRelocationAsync(rig.Source.Id, other, Ct);
        Assert.Equal(IdentityMatch.Verified, check.Match); // the comparison alone says "same storage" …
        Assert.True(check.FolderIdMissing);                // … but nothing proves it is the same folder
        Assert.True(check.NeedsConfirmation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, other, confirmedByUser: false, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Service.RelocateAsync(rig.Source.Id, other, confirmedByUser: false, Ct));
        Assert.True((await rig.CurrentAsync()).IsRemoved);
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count(i => removed.Ids.Contains(i.Id)));

        // The folder's own path again needs no question (that is how a folder on such a volume is scanned at all).
        var own = await rig.Service.CheckRelocationAsync(rig.Source.Id, rig.Root, Ct);
        Assert.False(own.NeedsConfirmation);
    }
}
