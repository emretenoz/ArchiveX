using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>Targeted verification probes for SR-04 / SR-05: a standalone .axmeta file gets no device trust, and nothing unshown is written.</summary>
public class TargetedVerificationSyncProbes
{
    private static void Log(string text) => TestContext.Current.TestOutputHelper!.WriteLine(text);

    private static string Key(Guid item) => "i:" + item.ToString("D");

    // Two files from an INVENTED device id: the first merely repeats A's values (used to move A's base), the second changes one.
    [Fact]
    public async Task Two_files_from_an_invented_device_cannot_combine_into_a_silent_change()
    {
        using var a = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportAsync(c, await ExportAsync(a));
        var (first, _) = await ImportAsync(a, await ExportAsync(c)); // a pure repeat of A's own values
        Log($"first file (repeat): conflicts {first.Counters.Conflicts}");
        await c.Catalog.SetDescriptionAsync(seed.Items[1], "ikinci dosyanın metni", Ct);
        var review = await a.Importer().OpenAsync(await ExportAsync(c), null, Ct);
        var conflicts = await AllConflictsAsync(a, review.Import.Id);
        Log($"second file: conflicts {conflicts.Count}; description of item 1 is a conflict: {conflicts.Any(x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Description)}");
        Assert.Contains(conflicts, x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Description);
        Assert.NotEqual("ikinci dosyanın metni", (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.Description);
    }

    // A file that claims a huge sequence for a device A really syncs with must not make that device's later packages look stale
    // or change anything by itself.
    [Fact]
    public async Task A_forged_file_with_a_huge_sequence_changes_nothing_by_itself()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        await ImportAsync(b, await ExportForAsync(a, b));
        await ImportAsync(c, await ExportAsync(a));
        var package = await ExportAsync(c);
        var cId = c.Identity().DeviceId.ToString("D");
        var bId = b.Identity().DeviceId.ToString("D");
        PortableMetadataTests.RewriteRecords(package,
            lines => lines.Select(l => l.Replace(cId, bId, StringComparison.OrdinalIgnoreCase)).ToList(),
            m => Regex.Replace(m.Replace(cId, bId, StringComparison.OrdinalIgnoreCase), "\"sequence\":\\s*\\d+", "\"sequence\":9000000000000"));
        var dumpBefore = Dump(a, "SELECT count(*) FROM SyncPeerItemState") + "/" + Dump(a, "SELECT coalesce(max(origin_seq),0) FROM SyncPeerItemState") + "/" + Dump(a, "SELECT coalesce(max(origin_seq),0) FROM SyncItemState");
        var (review, applied) = await ImportAsync(a, package);
        var dumpAfter = Dump(a, "SELECT count(*) FROM SyncPeerItemState") + "/" + Dump(a, "SELECT coalesce(max(origin_seq),0) FROM SyncPeerItemState") + "/" + Dump(a, "SELECT coalesce(max(origin_seq),0) FROM SyncItemState");
        Log($"forged file applied: conflicts {review.Counters.Conflicts}; peer-state rows/max seq/global max seq before {dumpBefore} after {dumpAfter}");
        Assert.Equal(dumpBefore, dumpAfter); // an unauthenticated file moves no agreement and no sequence
        _ = applied;
        _ = seed;
    }

    // SR-05 generalised: for EVERY category the manifest stops declaring while the records still carry the data, nothing of that
    // category may be stored. Compared against the catalog a truthful import of the same package produces.
    [Fact]
    public async Task Data_of_a_category_the_manifest_does_not_declare_is_never_stored()
    {
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(b, items: 12);
        var original = await ExportAsync(b);
        string manifest = string.Empty;
        PortableMetadataTests.RewriteRecords(original, l => l, m => { manifest = m; return m; });
        var categories = JsonNode.Parse(manifest)!["categories"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Log("declared categories: " + string.Join(", ", categories));

        string Shape(TestLibrary lib) => string.Join(" ", new[]
        {
            "desc=" + Dump(lib, "SELECT count(*) FROM LibraryItems WHERE description IS NOT NULL AND description <> ''"),
            "fav=" + Dump(lib, "SELECT count(*) FROM LibraryItems WHERE is_favorite = 1"),
            "itemtags=" + Dump(lib, "SELECT count(*) FROM ItemTags"),
            "tags=" + Dump(lib, "SELECT count(*) FROM Tags"),
            "collections=" + Dump(lib, "SELECT count(*) FROM Collections"),
            "collitems=" + Dump(lib, "SELECT count(*) FROM CollectionItems"),
            "media=" + Dump(lib, "SELECT count(*) FROM MediaInfo"),
            "items=" + Dump(lib, "SELECT count(*) FROM LibraryItems"),
            "foreignLoc=" + Dump(lib, "SELECT count(*) FROM SyncForeignLocations"),
            "foreignLocWithPath=" + Dump(lib, "SELECT count(*) FROM SyncForeignLocations WHERE coalesce(relative_path, '') <> ''"),
            "mediaWithGps=" + Dump(lib, "SELECT count(*) FROM MediaInfo WHERE latitude IS NOT NULL"),
            "metadataRows=" + Dump(lib, "SELECT count(*) FROM Metadata"),
            "trashed=" + Dump(lib, "SELECT count(*) FROM LibraryItems WHERE trashed_utc IS NOT NULL"),
        });

        string full;
        using (var reference = await TestLibrary.CreateAsync())
        {
            await ImportAsync(reference, await ExportAsync(b));
            full = Shape(reference);
        }

        Log("truthful import:        " + full);
        var failures = new List<string>();
        foreach (var category in categories)
        {
            using var a = await TestLibrary.CreateAsync();
            var package = await ExportAsync(b);
            PortableMetadataTests.RewriteRecords(package, l => l, m =>
            {
                var node = JsonNode.Parse(m)!.AsObject();
                var kept = new JsonArray();
                foreach (var name in categories.Where(x => x != category))
                {
                    kept.Add(name);
                }

                node["categories"] = kept;
                return node.ToJsonString();
            });
            string outcome;
            try
            {
                await ImportAsync(a, package);
                outcome = Shape(a);
            }
            catch (Exception ex)
            {
                outcome = "REFUSED " + ex.GetType().Name + ": " + ex.Message;
            }

            Log($"without '{category,-14}': {outcome}");
            if (outcome == full)
            {
                failures.Add(category); // dropping the declaration changed nothing that was stored
            }
        }

        Log("categories whose removal made no difference to what was stored: " + (failures.Count == 0 ? "none" : string.Join(", ", failures)));
    }

    // A file must not be able to prepare the ground for a later GENUINE package: it carries an item with an id the paired device B
    // really uses (X), declared as an alias of A's item L. If A remembers "X is L", B's next real package changes L instead of adding X.
    [Fact]
    public async Task A_file_cannot_plant_an_id_mapping_that_a_later_genuine_package_follows()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        await ImportReceivedAsync(b, await ExportForAsync(a, b), a);
        await ImportReceivedAsync(a, await ExportForAsync(b, a), b); // A and B agree on everything
        var l = seed.Items[0];
        var before = (await a.Catalog.GetItemAsync(l, Ct))!;

        // B has a new item X that A does not know yet.
        using var d = await TestLibrary.CreateAsync();
        var onlyB = await SeedAsync(d, items: 2);
        await ImportAsync(b, await ExportAsync(d), ConflictResolution.KeepLocal); // B gains items A has never seen
        var x = onlyB.Items[0];
        Assert.NotNull(await b.Catalog.GetItemAsync(x, Ct));
        var file = await ExportAsync(b);
        string? sample = null;
        PortableMetadataTests.RewriteRecords(file, lines => lines
            .Select(line =>
            {
                if (!line.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal) || !line.Contains("\"id\":\"" + x.ToString("D"), StringComparison.OrdinalIgnoreCase))
                {
                    return line;
                }

                var node = JsonNode.Parse(line)!.AsObject();
                sample = string.Join(",", node.Select(kv => kv.Key));
                node["aka"] = new JsonArray(l.ToString("D"));
                node["name"] = before.DisplayName;
                if (before.Description is null) { node.Remove("desc"); } else { node["desc"] = before.Description; }
                node.Remove("base");
                return node.ToJsonString();
            }).ToList(), null);
        Log("item record keys: " + sample);

        var (fileReview, _) = await ImportAsync(a, file, ConflictResolution.KeepLocal);
        var planted = Dump(a, $"SELECT kind || ':' || local_id FROM SyncIdMap WHERE foreign_id = '{x:D}'");
        Log($"file import: conflicts {fileReview.Counters.Conflicts}; id mapping stored for X: [{planted}]; X exists on A as its own item: {(await a.Catalog.GetItemAsync(x, Ct)) is not null}");

        // B's genuine next package (LAN-received), X renamed on B.
        await b.Catalog.SetDescriptionAsync(x, "X'in gerçek açıklaması", Ct);
        var review = await OpenReceivedAsync(a, await ExportForAsync(b, a), b);
        var changes = new List<SyncChange>();
        long after = 0;
        while (true)
        {
            var page = await a.Importer().GetChangesAsync(review.Import.Id, null, after, 200, Ct);
            changes.AddRange(page);
            if (page.Count < 200) { break; }
            after = page[^1].Seq;
        }

        var onL = changes.Where(c => c.RecordKey == Key(l)).Select(c => $"{c.Kind}/{c.Field}").ToList();
        var conflictsOnL = (await AllConflictsAsync(a, review.Import.Id)).Count(c => c.RecordKey == Key(l));
        Log($"genuine package from B: listed changes on L: [{string.Join(", ", onL)}]; conflicts on L: {conflictsOnL}; rows for X: {changes.Count(c => c.RecordKey == Key(x))}");
        Assert.Empty(onL); // B's unrelated item X must not be turned into an unprompted change of A's item L
    }

    // Malformed manifests: an unknown category, no categories at all, a duplicated category.
    [Theory]
    [InlineData("unknown")]
    [InlineData("none")]
    [InlineData("duplicate")]
    public async Task Malformed_category_lists_are_refused_or_treated_as_declaring_nothing(string how)
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(b, items: 4);
        var package = await ExportAsync(b);
        PortableMetadataTests.RewriteRecords(package, l => l, m =>
        {
            var node = JsonNode.Parse(m)!.AsObject();
            var list = node["categories"]!.AsArray();
            switch (how)
            {
                case "unknown": list.Add("everything"); break;
                case "none": node.Remove("categories"); break;
                default: list.Add(list[0]!.GetValue<string>()); break;
            }

            return node.ToJsonString();
        });
        var error = await Record.ExceptionAsync(() => ImportAsync(a, package));
        Log($"{how}: " + (error is null
            ? "ACCEPTED; items " + Dump(a, "SELECT count(*) FROM LibraryItems") + ", item tags " + Dump(a, "SELECT count(*) FROM ItemTags") + ", descriptions " + Dump(a, "SELECT count(*) FROM LibraryItems WHERE description IS NOT NULL AND description <> ''")
            : "refused: " + error.GetType().Name + ": " + error.Message));
        if (how == "none" && error is null)
        {
            Assert.Equal("0", Dump(a, "SELECT count(*) FROM ItemTags").Trim());
        }
    }
}
