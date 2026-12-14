using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Catalog;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.Hybrid;

/// <summary>
/// Safety re-audit probes for RA-01 (adversarial cases around identity adoption and reattachment), copied from
/// docs/audits/check2-safety-reaudit-probes/Hybrid.MultiStorageTests.SafetyReaudit.cs. Unchanged except for the end of
/// <see cref="Safety_reattaching_a_removed_folder_into_its_own_subfolder_terminates"/> (marked ADAPTED there).
/// </summary>
public partial class MultiStorageTests
{
    private static void Say(string text) => TestContext.Current.TestOutputHelper!.WriteLine(text.Replace(Environment.UserName, "<user>", StringComparison.OrdinalIgnoreCase));

    private static async Task DumpAsync(Rig rig, string title)
    {
        Say("--- " + title);
        foreach (var trashed in new[] { false, true })
        {
            foreach (var i in await rig.ItemsAsync(trashed: trashed))
            {
                var locations = await rig.Library.Catalog.GetLocationsAsync(i.Id, Ct);
                Say($"  {(trashed ? "TRASH " : "active")} {i.DisplayName} [{i.Availability}] " + string.Join(" | ", locations.Select(l => l.ToString())));
            }
        }
    }

    // The user confirms the WRONG folder: same file names, different content (and one file absent). Nothing may be lost, and the
    // catalog must not present old facts (hashes) as facts about the new files.
    [Fact]
    public async Task Safety_reattaching_to_a_wrong_folder_loses_nothing_and_does_not_keep_stale_content_facts()
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var wrong = rig.Library.Directory.Combine("Yanlış", "Arşiv");
        foreach (var file in Directory.GetFiles(rig.Root, "*", SearchOption.AllDirectories).Skip(1))
        {
            var target = Path.Combine(wrong, Path.GetRelativePath(rig.Root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "completely different content " + Guid.NewGuid());
        }

        var originalSnapshot = HybridFixture.Snapshot(rig.Root);
        var wrongSnapshot = HybridFixture.Snapshot(wrong);
        var report = await rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, wrong, confirmedByUser: true, Ct);
        Say($"reattach: restored {report.Restored}");
        await rig.ScanAsync();
        await DumpAsync(rig, "after reattach to the wrong folder + scan");

        Assert.Equal(originalSnapshot, HybridFixture.Snapshot(rig.Root)); // the real folder's files untouched
        Assert.Equal(wrongSnapshot, HybridFixture.Snapshot(wrong));       // the wrong folder's files untouched
        var all = (await rig.ItemsAsync()).Concat(await rig.ItemsAsync(trashed: true)).Select(i => i.Id).OrderBy(i => i).ToList();
        Assert.Equal(removed.Ids, all.Intersect(removed.Ids).OrderBy(i => i).ToList()); // every original item still exists
        Assert.Contains(await rig.Library.Tags.GetTagsForItemAsync(removed.ReportId, Ct), t => t.Id == removed.TagId);

        // The way back: locate the real folder again.
        await rig.Service.RelocateAsync(rig.Source.Id, rig.Root, confirmedByUser: true, Ct);
        await rig.ScanAsync();
        await DumpAsync(rig, "after pointing back at the real folder + scan");
        Assert.Equal(removed.ReportId, (await rig.Library.Catalog.FindByPathAsync(Path.Combine(rig.Root, "rapor.pdf"), Ct))!.Id);
    }

    // Registering a COPY of the removed folder (other identity) without any confirmation must not silently adopt the removed folder.
    [Fact]
    public async Task Safety_registering_a_copy_elsewhere_does_not_silently_adopt_the_removed_folder()
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var copy = rig.Library.Directory.Combine("Kopya", "Arşiv");
        CopyTree(rig.Root, copy);

        string outcome;
        try
        {
            var s = await rig.Sources.RegisterAsync(copy, null, Ct);
            outcome = $"registered; same id as the removed folder: {s.Id == rig.Source.Id}";
            Assert.NotEqual(rig.Source.Id, s.Id);
        }
        catch (CatalogConflictException ex)
        {
            outcome = "refused: " + ex.Message;
        }

        Say(outcome);
        Say($"trashed {(await rig.ItemsAsync(trashed: true)).Count}, active {(await rig.ItemsAsync()).Count}, sources {(await rig.Sources.ListAsync(Ct)).Count}");
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count(i => removed.Ids.Contains(i.Id)));
    }

    // Reattaching onto ArchiveX's own data, the vault, or another registered folder must be refused and change nothing.
    [Theory]
    [InlineData("data")]
    [InlineData("other-source")]
    [InlineData("inside-other-source")]
    public async Task Safety_reattaching_onto_archivex_data_or_another_registered_folder_is_refused(string where)
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var other = rig.Library.Directory.Combine("Diğer");
        Directory.CreateDirectory(Path.Combine(other, "alt"));
        File.WriteAllText(Path.Combine(other, "alt", "x.txt"), "x");
        await rig.Sources.RegisterAsync(other, null, Ct);
        var target = where switch
        {
            "data" => rig.Library.Get<IAppPaths>().Root,
            "other-source" => other,
            _ => Path.Combine(other, "alt"),
        };

        var error = await Record.ExceptionAsync(() => rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, target, confirmedByUser: true, Ct));
        Say($"{where}: {(error is null ? "ACCEPTED" : error.GetType().Name + ": " + error.Message)}");
        Say($"removed folder still removed: {(await rig.CurrentAsync()).IsRemoved}; root: {(await rig.CurrentAsync()).RootPath}");
        Assert.NotNull(error);
        Assert.True((await rig.CurrentAsync()).IsRemoved);
        Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count(i => removed.Ids.Contains(i.Id)));
    }

    // A volume that reports no folder file id (some shares, FAT-family media): adding an UNRELATED folder on it must not be taken
    // for the removed one without asking.
    [Fact]
    public async Task Safety_an_unrelated_folder_on_a_volume_without_folder_ids_is_not_adopted_as_the_removed_one()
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
        File.WriteAllText(Path.Combine(other, "başka.txt"), "unrelated");

        var added = await rig.Sources.RegisterAsync(other, null, Ct);
        Say($"added unrelated folder: same id as removed = {added.Id == rig.Source.Id}; root = {added.RootPath}");
        Say($"trashed {(await rig.ItemsAsync(trashed: true)).Count}, active {(await rig.ItemsAsync()).Count}, sources {(await rig.Sources.ListAsync(Ct)).Count}");
        if (added.Id == rig.Source.Id)
        {
            await rig.ScanAsync();
            await DumpAsync(rig, "after the scan of the wrongly adopted folder");
            var tagged = await rig.Library.Catalog.FindByPathAsync(Path.Combine(other, "rapor.pdf"), Ct);
            Say($"item now at the unrelated rapor.pdf: {tagged?.Id} (the tagged original item was {removed.ReportId})");
        }

        Assert.NotEqual(rig.Source.Id, added.Id);
    }

    // The user points the removed folder at one of its own subfolders (confirmed). The path rewrite must terminate and not nest paths.
    [Fact]
    public async Task Safety_reattaching_a_removed_folder_into_its_own_subfolder_terminates()
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        var sub = Path.Combine(rig.Root, "Fotoğraflar");
        var error = await Record.ExceptionAsync(() => rig.Service.ReattachRemovedFolderAsync(rig.Source.Id, sub, confirmedByUser: true, Ct));
        Say("reattach into own subfolder: " + (error is null ? "ACCEPTED" : error.GetType().Name + ": " + error.Message));
        var total = 0;
        var rounds = 0;
        for (; rounds < 12; rounds++)
        {
            var n = await rig.States.RelocateBatchAsync(rig.Source.Id, 100, Ct);
            total += n;
            if (n == 0)
            {
                break;
            }
        }

        Say($"rewrite rounds: {rounds}, rows rewritten in total: {total}");
        await DumpAsync(rig, "paths after the rewrite rounds");
        Assert.True(rounds < 12, "The path rewrite did not terminate.");
        var paths = new List<string>();
        foreach (var i in (await rig.ItemsAsync()).Concat(await rig.ItemsAsync(trashed: true)))
        {
            paths.AddRange((await rig.Library.Catalog.GetLocationsAsync(i.Id, Ct)).Select(l => l.Path ?? string.Empty));
        }

        // ADAPTED (remediation of SR-02; the original probe in docs/audits/check2-safety-reaudit-probes/ is unchanged): the original
        // asserted that no path contains "Fotoğraflar\Fotoğraflar" right after the rewrite. A single-pass rewrite (the remedy the
        // re-audit names) maps the original Fotoğraflar\tatil.jpg to <new root>\Fotoğraflar\tatil.jpg, which is exactly one such path.
        // What the probe guards against is runaway nesting, and that the catalog ends at the real files: both are asserted here.
        Assert.DoesNotContain(paths, p => p.Contains(@"Fotoğraflar\Fotoğraflar\Fotoğraflar", StringComparison.Ordinal));
        await rig.ScanAsync();
        var afterScan = new List<string>();
        foreach (var i in await rig.ItemsAsync())
        {
            afterScan.AddRange((await rig.Library.Catalog.GetLocationsAsync(i.Id, Ct)).Select(l => l.Path ?? string.Empty));
        }

        Assert.DoesNotContain(afterScan, p => p.Contains(@"Fotoğraflar\Fotoğraflar", StringComparison.Ordinal));
        Assert.Equal(removed.Ids, (await rig.ItemsAsync()).Select(i => i.Id).OrderBy(i => i).ToList());
    }

    // Restore, then the same Restore again, then remove and restore again: ids, tags and collections survive repeated cycles.
    [Fact]
    public async Task Safety_repeated_remove_and_restore_cycles_keep_identity()
    {
        using var rig = await Rig.CreateAsync();
        var removed = await TagAndRemoveAsync(rig);
        for (var round = 0; round < 3; round++)
        {
            var report = await rig.Service.RestoreFromTrashAsync(removed.Ids, Ct);
            var again = await rig.Service.RestoreFromTrashAsync(removed.Ids, Ct);
            Say($"round {round}: restored {report.Restored}, second call {again.Restored}");
            await rig.ScanAsync();
            await AssertBackAsync(rig, removed);
            await RemoveFolderAsync(rig);
            Assert.Equal(4, (await rig.ItemsAsync(trashed: true)).Count);
        }
    }
}
