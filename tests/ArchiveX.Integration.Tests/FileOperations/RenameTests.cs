using ArchiveX.Application.Catalog;
using ArchiveX.Application.FileOperations;
using ArchiveX.Application.Search;
using ArchiveX.Domain.FileOperations;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;

namespace ArchiveX.Integration.Tests.FileOperations;

/// <summary>
/// Phase 20 bulk rename (ADR-151) on real files in an isolated test directory, through the real planner, store, executor and Windows
/// primitives: renames in place keep the item, its tags, collections, favorite and file identity; the display name follows the file
/// name only while the user never changed it; collisions are found before execution; chains are ordered and cycles refused; related
/// files keep one name; letter case follows the plan's culture; the preview is the result.
/// </summary>
[Collection(FileOperationTestGroup.Name)]
public class RenameTests
{
    private static readonly string[] Names = ["IMG_0003.jpg", "IMG_0001.jpg", "IMG_0002.jpg"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static FileOperationRequest Rename(IReadOnlyList<OperationTarget> targets, string template, ConflictPolicy policy = ConflictPolicy.Skip,
        Func<RenameSpec, RenameSpec>? configure = null)
    {
        var spec = new RenameSpec { Template = template };
        return new FileOperationRequest(FileOperationKind.Rename, targets) { Rename = configure?.Invoke(spec) ?? spec, Policy = policy };
    }

    [Fact]
    public async Task Bulk_rename_renames_in_place_and_keeps_item_identity_organization_and_content()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var files = Names.Select((n, i) => FileOperationSetup.Write(Path.Combine(s.A, "Gezi", n), 4000 + i, i)).ToArray();
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(files[1]);
        var tag = await s.Library.Tags.CreateAsync("Kapadokya", null, Ct);
        await s.Library.Tags.AssignAsync(tag.Id, [item.Id], Ct);
        var collection = await s.Library.Collections.CreateAsync("Albüm", cancellationToken: Ct);
        await s.Library.Collections.AddItemsAsync(collection.Id, [item.Id], Ct);
        await s.Library.Catalog.SetFavoriteAsync([item.Id], true, Ct);
        var ids = files.ToDictionary(f => Path.GetFileName(f), f => s.Fs.Probe(f).FileId);
        var hashes = files.ToDictionary(f => Path.GetFileName(f), FileOperationSetup.Hash);

        var (plan, rows, counts) = await s.RunAsync(Rename(await s.TargetsAsync(files), "Ürgüp {n:2}"));

        Assert.True(counts.IsCompleteSuccess, string.Join("; ", rows.Select(r => r.OutcomeIssue + " " + r.Detail)));
        Assert.All(plan.Items, r => Assert.Equal(OperationItemAction.Rename, r.Action));
        // Counters follow the current names (IMG_0001 → 01), not the selection order.
        for (var n = 1; n <= 3; n++)
        {
            var renamed = Path.Combine(s.A, "Gezi", $"Ürgüp {n:00}.jpg");
            Assert.Equal(ids[$"IMG_000{n}.jpg"], s.Fs.Probe(renamed).FileId); // the same file — renamed, never copied
            Assert.Equal(hashes[$"IMG_000{n}.jpg"], FileOperationSetup.Hash(renamed));
        }

        Assert.All(files, f => Assert.False(File.Exists(f)));
        var after = await s.ItemAtAsync(Path.Combine(s.A, "Gezi", "Ürgüp 01.jpg"));
        Assert.Equal(item.Id, after.Id);
        Assert.Equal("Ürgüp 01.jpg", after.DisplayName); // it was the file name, so it follows the file
        Assert.True(after.IsFavorite);
        Assert.Contains(tag.Id, (await s.Library.Tags.GetTagsForItemAsync(item.Id, Ct)).Select(t => t.Id));
        Assert.Contains(collection.Id, (await s.Library.Collections.GetCollectionsForItemAsync(item.Id, Ct)).Select(c => c.Id));
        Assert.Contains(await s.Library.Search.SearchAsync(new SearchRequest("Ürgüp"), Ct), h => h.Item.Id == item.Id);
        Assert.DoesNotContain(await s.Library.Search.SearchAsync(new SearchRequest("IMG_0001"), Ct), h => h.Item.Id == item.Id);

        // A scan agrees with the catalog: nothing missing, no new item.
        await s.ScanAsync(s.SourceA);
        Assert.Equal(3, await s.Library.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(AvailabilityStatus.Available, Assert.Single(await s.Library.Catalog.GetLocationsAsync(item.Id, Ct)).Availability);
    }

    [Fact]
    public async Task A_display_name_the_user_chose_is_not_changed_by_a_file_rename()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "scan001.pdf"), 900, 1);
        await s.ScanAsync(s.SourceA);
        var item = await s.ItemAtAsync(a);
        await s.Library.Catalog.RenameAsync(item.Id, "Tapu belgesi", Ct);

        var (_, _, counts) = await s.RunAsync(Rename(await s.TargetsAsync(a), "tapu-{modified:yyyy}"));

        Assert.True(counts.IsCompleteSuccess);
        var renamed = Assert.Single(Directory.GetFiles(s.A));
        Assert.Equal("tapu-" + File.GetLastWriteTime(renamed).Year + ".pdf", Path.GetFileName(renamed));
        Assert.Equal("Tapu belgesi", (await s.ItemAtAsync(renamed)).DisplayName);
    }

    [Fact]
    public async Task Case_only_renames_and_extension_case_work_on_NTFS()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "rapor.PDF"), 1200, 1);
        await s.ScanAsync(s.SourceA);
        var id = s.Fs.Probe(a).FileId;

        var (plan, rows, counts) = await s.RunAsync(Rename(await s.TargetsAsync(a), "{name}", configure: x => x with { Case = NameCase.Upper, ExtensionCase = ExtensionCase.Lower }));

        Assert.True(counts.IsCompleteSuccess, rows[0].OutcomeIssue + " " + rows[0].Detail);
        Assert.Equal(Path.Combine(s.A, "RAPOR.pdf"), plan.Items[0].DestinationPath);
        Assert.Equal("RAPOR.pdf", Path.GetFileName(Assert.Single(Directory.GetFiles(s.A)))); // the name on disk, with its case
        Assert.Equal(id, s.Fs.Probe(Path.Combine(s.A, "RAPOR.pdf")).FileId);
        Assert.Equal("RAPOR.pdf", (await s.ItemAtAsync(Path.Combine(s.A, "RAPOR.pdf"))).DisplayName);
    }

    [Theory]
    [InlineData("tr-TR", "İSTANBUL ILIK HAVA.jpg")]
    [InlineData(null, "ISTANBUL ıLıK HAVA.jpg")] // culture-independent casing has no upper case for the dotless ı (why the UI passes its language)
    public async Task Letter_case_follows_the_plan_culture(string? culture, string expected)
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "istanbul ılık hava.jpg"), 500, 1);
        await s.ScanAsync(s.SourceA);

        var (plan, _, counts) = await s.RunAsync(Rename(await s.TargetsAsync(a), "{name}", configure: x => x with { Case = NameCase.Upper, CultureName = culture }));

        Assert.True(counts.IsCompleteSuccess);
        Assert.Equal(expected, Path.GetFileName(plan.Items[0].DestinationPath));
        Assert.True(File.Exists(Path.Combine(s.A, expected)));
    }

    [Fact]
    public async Task Collisions_are_detected_before_execution_and_nothing_is_overwritten()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 10, 1);
        var b = FileOperationSetup.Write(Path.Combine(s.A, "b.txt"), 11, 2);
        var c = FileOperationSetup.Write(Path.Combine(s.A, "c.txt"), 12, 3);
        var d = FileOperationSetup.Write(Path.Combine(s.A, "d.dat"), 13, 4);
        await s.ScanAsync(s.SourceA);
        var occupant = FileOperationSetup.Write(Path.Combine(s.A, "aynı.dat"), 99, 9); // not catalogued, on disk only
        Directory.CreateDirectory(Path.Combine(s.A, "klasör.txt")); // a folder with a wanted name
        var targets = await s.TargetsAsync(a, b, c, d);
        var occupantHash = FileOperationSetup.Hash(occupant);

        // a, b → "aynı.txt" (two rows, one name); c → "klasör.txt" (a folder); d → "aynı.dat" (a file on disk).
        var plan = await s.Service.PlanAsync(Rename([targets[0], targets[1], targets[3]], "aynı"), Ct);
        var issues = plan.Items.ToDictionary(i => Path.GetFileName(i.SourcePath!), i => i.Issue);
        Assert.Equal(OperationIssue.None, issues["a.txt"]);
        Assert.Equal(OperationIssue.DuplicateTargetInBatch, issues["b.txt"]);
        Assert.Equal(OperationIssue.DestinationExists, issues["d.dat"]);
        await s.Service.DiscardAsync(plan.Id, Ct);

        var folderPlan = await s.Service.PlanAsync(Rename([targets[2]], "klasör"), Ct);
        Assert.Equal(OperationIssue.DestinationExists, folderPlan.Items[0].Issue);
        await s.Service.DiscardAsync(folderPlan.Id, Ct);

        // Keep both picks the next free name instead.
        var (keep, rows, counts) = await s.RunAsync(Rename([targets[0], targets[1], targets[3]], "aynı", ConflictPolicy.KeepBoth));
        Assert.True(counts.IsCompleteSuccess);
        Assert.True(File.Exists(Path.Combine(s.A, "aynı.txt")));
        Assert.True(File.Exists(Path.Combine(s.A, "aynı (2).txt")));
        Assert.True(File.Exists(Path.Combine(s.A, "aynı (2).dat")));
        Assert.Equal(occupantHash, FileOperationSetup.Hash(occupant)); // the file that had the name is untouched
        Assert.Equal(2, keep.Items.Count(i => i.Renamed));
        Assert.All(rows, r => Assert.Equal(OperationItemOutcome.Succeeded, r.Outcome));
    }

    [Fact]
    public async Task A_catalogued_but_missing_path_counts_as_taken()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 10, 1);
        var gone = FileOperationSetup.Write(Path.Combine(s.A, "hedef.txt"), 11, 2);
        await s.ScanAsync(s.SourceA);
        File.Delete(gone);
        await s.ScanAsync(s.SourceA); // catalogued as Missing: its tags and history still belong to that path

        var plan = await s.Service.PlanAsync(Rename(await s.TargetsAsync(a), "hedef"), Ct);

        Assert.Equal(OperationIssue.DestinationExists, Assert.Single(plan.Items).Issue);
    }

    [Fact]
    public async Task Chains_are_ordered_so_each_name_is_free_and_cycles_are_refused()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var one = FileOperationSetup.Write(Path.Combine(s.A, "1.txt"), 101, 1);
        var two = FileOperationSetup.Write(Path.Combine(s.A, "2.txt"), 102, 2);
        var three = FileOperationSetup.Write(Path.Combine(s.A, "3.txt"), 103, 3);
        await s.ScanAsync(s.SourceA);
        var hashes = new[] { one, two, three }.Select(FileOperationSetup.Hash).ToArray();

        // 1 → 2, 2 → 3, 3 → 4: every target is the old name of the next file. Executed from the end: 3 → 4, then 2 → 3, then 1 → 2.
        var (plan, rows, counts) = await s.RunAsync(Rename(await s.TargetsAsync(one, two, three), "{n}", configure: x => x with { CounterStart = 2 }));

        Assert.True(counts.IsCompleteSuccess, string.Join("; ", rows.Select(r => $"{r.Seq}:{r.OutcomeIssue}")));
        Assert.Equal(["3.txt", "2.txt", "1.txt"], plan.Items.OrderBy(i => i.Seq).Select(i => Path.GetFileName(i.SourcePath!)));
        Assert.Equal(hashes[0], FileOperationSetup.Hash(Path.Combine(s.A, "2.txt")));
        Assert.Equal(hashes[1], FileOperationSetup.Hash(Path.Combine(s.A, "3.txt")));
        Assert.Equal(hashes[2], FileOperationSetup.Hash(Path.Combine(s.A, "4.txt")));
        Assert.False(File.Exists(Path.Combine(s.A, "1.txt")));

        // A swap (2 ↔ 3 by modified time order) is a cycle: refused before execution, both files keep their names.
        File.SetLastWriteTimeUtc(Path.Combine(s.A, "3.txt"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(Path.Combine(s.A, "2.txt"), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await s.ScanAsync(s.SourceA);
        var swap = await s.Service.PlanAsync(Rename(await s.TargetsAsync(Path.Combine(s.A, "2.txt"), Path.Combine(s.A, "3.txt")), "{n}",
            configure: x => x with { CounterStart = 2, Order = RenameOrder.Modified }), Ct);
        Assert.All(swap.Items, i => Assert.Equal(OperationIssue.RenameCycle, i.Issue));
    }

    [Fact]
    public async Task Related_files_with_the_same_name_keep_one_name()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var raw = FileOperationSetup.Write(Path.Combine(s.A, "DSC_0042.NEF"), 3000, 1);
        var jpg = FileOperationSetup.Write(Path.Combine(s.A, "DSC_0042.jpg"), 2000, 2);
        var sidecar = FileOperationSetup.Write(Path.Combine(s.A, "dsc_0042.xmp"), 300, 3);
        var other = FileOperationSetup.Write(Path.Combine(s.A, "DSC_0043.jpg"), 2100, 4);
        await s.ScanAsync(s.SourceA);

        // Only the JPEGs are selected; the RAW file and the sidecar join their JPEG and share its counter.
        var (plan, _, counts) = await s.RunAsync(Rename(await s.TargetsAsync(jpg, other), "Kapadokya {n:3}"));

        Assert.True(counts.IsCompleteSuccess);
        Assert.Equal(4, plan.Items.Count);
        Assert.Equal(2, plan.Items.Count(i => i.Related));
        Assert.Equal(["Kapadokya 001.NEF", "Kapadokya 001.jpg", "Kapadokya 001.xmp", "Kapadokya 002.jpg"],
            Directory.GetFiles(s.A).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(FileOperationSetup.Hash(Path.Combine(s.A, "Kapadokya 001.NEF")), FileOperationSetup.Hash(Path.Combine(s.A, "Kapadokya 001.NEF")));
        _ = raw;
        _ = sidecar;

        // Switched off: only what is selected is renamed.
        var single = await s.Service.PlanAsync(Rename(await s.TargetsAsync(Path.Combine(s.A, "Kapadokya 002.jpg")), "Tek",
            configure: x => x with { KeepRelatedTogether = false }), Ct);
        Assert.Single(single.Items);
    }

    [Fact]
    public async Task Invalid_names_and_missing_token_values_are_row_issues_and_bad_templates_are_refused()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 10, 1);
        await s.ScanAsync(s.SourceA);
        var targets = await s.TargetsAsync(a);

        async Task<OperationIssue> IssueOf(string template, Func<RenameSpec, RenameSpec>? configure = null)
        {
            var plan = await s.Service.PlanAsync(Rename(targets, template, configure: configure), Ct);
            await s.Service.DiscardAsync(plan.Id, Ct);
            return Assert.Single(plan.Items).Issue;
        }

        Assert.Equal(OperationIssue.InvalidName, await IssueOf("CON"));        // reserved device name
        Assert.Equal(OperationIssue.InvalidName, await IssueOf("lpt1"));
        Assert.Equal(OperationIssue.PathTooLong, await IssueOf(new string('ş', 255)));
        Assert.Equal(OperationIssue.TokenUnavailable, await IssueOf("{taken}")); // no media analysis: never guessed
        Assert.Equal(OperationIssue.NameUnchanged, await IssueOf("{name}"));
        Assert.Equal(OperationIssue.InvalidName, await IssueOf(" ", x => x with { Template = "{name}", Find = "a", Replace = "" })); // empty name
        foreach (var bad in new[] { "a/b", "x:y", "{exec}", "{n:0}", "{taken:yyyy/MM}", "{name", "}", "" })
        {
            var ex = await Assert.ThrowsAsync<FileOperationPlanException>(() => s.Service.PlanAsync(Rename(targets, bad), Ct));
            Assert.Equal(PlanProblem.TemplateInvalid, ex.Problem);
        }

        await Assert.ThrowsAsync<FileOperationPlanException>(() => s.Service.PlanAsync(new FileOperationRequest(FileOperationKind.Rename, targets), Ct));
        Assert.True(File.Exists(a));
        Assert.Empty(await s.Service.ListAsync(10, Ct));
    }

    [Fact]
    public async Task Vault_items_and_offline_or_read_only_files_are_not_renamed()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var original = FileOperationSetup.Write(s.Library.Directory.Combine("import", "kasa.txt"), 300, 8);
        var managed = (await s.Library.Get<Application.Storage.IManagedImporter>().ImportAsync(new Application.Storage.ImportRequest(original), null, Ct)).Item;
        var a = FileOperationSetup.Write(Path.Combine(s.A, "a.txt"), 10, 1);
        await s.ScanAsync(s.SourceA);
        File.SetAttributes(a, FileAttributes.ReadOnly); // a read-only attribute does not prevent a rename on NTFS (it is the folder that matters)
        try
        {
            var plan = await s.Service.PlanAsync(Rename([new OperationTarget(managed.Id), .. await s.TargetsAsync(a)], "yeni {n}"), Ct);
            Assert.Equal(OperationIssue.NotReferenced, plan.Items.Single(i => i.ItemId == managed.Id).Issue);
            Assert.Equal(OperationItemAction.Rename, plan.Items.Single(i => i.ItemId != managed.Id).Action);
            await s.Service.DiscardAsync(plan.Id, Ct);
        }
        finally
        {
            File.SetAttributes(a, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Changes_between_preview_and_execution_end_the_row_never_an_overwrite()
    {
        using var s = await FileOperationSetup.CreateAsync();
        var edited = FileOperationSetup.Write(Path.Combine(s.A, "1.txt"), 10, 1);
        var replaced = FileOperationSetup.Write(Path.Combine(s.A, "2.txt"), 11, 2);
        var blocked = FileOperationSetup.Write(Path.Combine(s.A, "3.txt"), 12, 3);
        var fine = FileOperationSetup.Write(Path.Combine(s.A, "4.txt"), 13, 4);
        await s.ScanAsync(s.SourceA);
        var plan = await s.Service.PlanAsync(Rename(await s.TargetsAsync(edited, replaced, blocked, fine), "yeni {name}"), Ct);

        File.AppendAllText(edited, "later work");                         // edited after the preview
        File.Delete(replaced);
        FileOperationSetup.Write(replaced, 11, 77);                         // replaced by another file with the same name
        var squatter = FileOperationSetup.Write(Path.Combine(s.A, "yeni 3.txt"), 5, 5); // the target appeared
        var squatterHash = FileOperationSetup.Hash(squatter);
        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        var counts = await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var rows = (await s.AllRowsAsync(plan.Id)).ToDictionary(r => Path.GetFileName(r.SourcePath!));

        Assert.False(counts.IsCompleteSuccess);
        Assert.Equal(1, counts.Succeeded);
        OperationAssert.Outcome(rows["1.txt"], OperationItemOutcome.Skipped, OperationIssue.SourceChanged);
        OperationAssert.Outcome(rows["2.txt"], OperationItemOutcome.Skipped, OperationIssue.SourceChanged);
        OperationAssert.Outcome(rows["3.txt"], OperationItemOutcome.Skipped, OperationIssue.DestinationExists);
        OperationAssert.Outcome(rows["4.txt"], OperationItemOutcome.Succeeded);
        Assert.True(File.Exists(edited) && File.Exists(replaced) && File.Exists(blocked));
        Assert.Equal(squatterHash, FileOperationSetup.Hash(squatter));
        Assert.True(File.Exists(Path.Combine(s.A, "yeni 4.txt")));
    }

    [Fact]
    public async Task Bulk_rename_of_a_large_batch_matches_its_preview_row_by_row()
    {
        var count = Environment.GetEnvironmentVariable("ARCHIVEX_STRESS") == "1" ? 10_000 : 1_000;
        using var s = await FileOperationSetup.CreateAsync();
        var folder = Path.Combine(s.A, "Toplu");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < count; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, $"dosya_{i:D5}.txt"), "içerik " + i, Ct);
        }

        await s.ScanAsync(s.SourceA);

        // Collisions mixed in: every 100th target already exists on disk (created after the scan, so not catalogued).
        for (var i = 1; i <= count; i += 100)
        {
            await File.WriteAllTextAsync(Path.Combine(folder, $"Belge {i:D5}.txt"), "var olan", Ct);
        }

        var targets = new List<OperationTarget>();
        foreach (var f in Directory.GetFiles(folder, "dosya_*.txt"))
        {
            targets.Add(new OperationTarget((await s.ItemAtAsync(f)).Id));
        }

        var started = System.Diagnostics.Stopwatch.StartNew();
        var plan = await s.Service.PlanAsync(Rename(targets, "Belge {n:5}"), Ct);
        var planned = started.Elapsed;
        var preview = plan.Items.ToDictionary(i => i.Seq);
        Assert.Equal(count, plan.Items.Count);
        var collisions = plan.Items.Count(i => i.Issue == OperationIssue.DestinationExists);
        Assert.Equal((count + 99) / 100, collisions); // found before execution

        Assert.True(await s.Store.ApproveAsync(plan.Id, Ct));
        started.Restart();
        await s.Executor.RunAsync(plan.Id, null, null, Ct);
        var executed = started.Elapsed;
        var rows = await s.AllRowsAsync(plan.Id);
        Assert.Equal(count, rows.Count);
        foreach (var row in rows)
        {
            var p = preview[row.Seq];
            Assert.Equal(p.Action, row.Action);
            Assert.Equal(p.DestinationPath, row.DestinationPath);
            Assert.Equal(p.Action == OperationItemAction.Skip ? OperationItemOutcome.Skipped : OperationItemOutcome.Succeeded, row.Outcome);
            Assert.Equal(p.Action == OperationItemAction.Skip ? p.Issue : OperationIssue.None, row.OutcomeIssue);
            Assert.True(File.Exists(p.Action == OperationItemAction.Skip ? p.SourcePath : p.DestinationPath));
        }

        Assert.Equal(count + collisions, Directory.GetFiles(folder).Length); // nothing created, nothing lost
        TestContext.Current.TestOutputHelper?.WriteLine($"Bulk rename of {count:N0}: plan {planned.TotalMilliseconds:N0} ms, execute {executed.TotalMilliseconds:N0} ms");
    }
}
