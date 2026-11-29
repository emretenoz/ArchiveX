using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>Safety re-audit probes for RA-03: a .axmeta FILE is unauthenticated; whatever it claims must not buy it trust.</summary>
public class SafetyReauditSyncProbes
{
    private static void Log(string text) => TestContext.Current.TestOutputHelper!.WriteLine(text);

    private static async Task<IReadOnlyList<SyncChange>> AllChangesAsync(TestLibrary lib, Guid importId)
    {
        var all = new List<SyncChange>();
        long after = 0;
        while (true)
        {
            var page = await lib.Importer().GetChangesAsync(importId, null, after, 200, Ct);
            all.AddRange(page);
            if (page.Count < 200)
            {
                return all;
            }

            after = page[^1].Seq;
        }
    }

    // A and B are in sync. A third party crafts a file that CLAIMS to come from B and carries another description.
    [Fact]
    public async Task A_file_claiming_a_synced_devices_id_does_not_inherit_that_devices_trust()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportAsync(b, await ExportForAsync(a, b));
        await ImportAsync(a, await ExportAsync(b));           // A and B now have an agreement
        await ImportAsync(c, await ExportAsync(a));           // the attacker only needs any copy of A's data
        var before = (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description;
        await c.Catalog.SetDescriptionAsync(seed.Items[0], "saldırganın metni", Ct);
        var package = await ExportAsync(c);
        var cId = c.Identity().DeviceId.ToString("D");
        var bId = b.Identity().DeviceId.ToString("D");
        PortableMetadataTests.RewriteRecords(package,
            lines => lines.Select(l => l.Replace(cId, bId, StringComparison.OrdinalIgnoreCase)).ToList(),
            m => Regex.Replace(m.Replace(cId, bId, StringComparison.OrdinalIgnoreCase), "\"sequence\":\\s*\\d+", "\"sequence\":500"));

        var review = await a.Importer().OpenAsync(package, null, Ct);
        var key = "i:" + seed.Items[0].ToString("D");
        var conflicts = await AllConflictsAsync(a, review.Import.Id);
        var changes = await AllChangesAsync(a, review.Import.Id);
        var asConflict = conflicts.Any(x => x.RecordKey == key && x.Field == ConflictField.Description);
        var asChange = changes.Any(x => x.RecordKey == key && x.Field == ConflictField.Description);
        Log($"claimed origin accepted as: {review.Import.Origin}; conflicts {conflicts.Count}, listed changes {changes.Count}");
        Log($"description of item 0: conflict={asConflict}, silent listed change={asChange}; local value before: '{before}'");
        Assert.True(asConflict, "A file that merely claims B's device id had its change taken without a conflict.");
    }

    // A package whose manifest does not list the 'descriptions' category but whose item records carry a description.
    [Fact]
    public async Task A_description_not_shown_in_the_review_is_not_written()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 2);
        var seedB = await SeedAsync(b, items: 3); // unknown to A: they will be created
        var package = await ExportAsync(b);
        string? manifestBefore = null, manifestAfter = null;
        PortableMetadataTests.RewriteRecords(package,
            lines => lines.Select(l =>
            {
                if (!l.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal))
                {
                    return l;
                }

                var node = JsonNode.Parse(l)!.AsObject();
                node["desc"] = "GİZLİ AÇIKLAMA";
                return node.ToJsonString();
            }).ToList(),
            m =>
            {
                manifestBefore = m;
                manifestAfter = m.Replace("\"descriptions\",", string.Empty, StringComparison.Ordinal).Replace(",\"descriptions\"", string.Empty, StringComparison.Ordinal);
                return manifestAfter;
            });
        Log("categories removed from manifest: " + (manifestBefore != manifestAfter));

        var (review, applied) = await ImportAsync(a, package);
        var changes = await AllChangesAsync(a, review.Import.Id);
        var shown = changes.Any(c => (c.IncomingText ?? string.Empty).Contains("GİZLİ", StringComparison.Ordinal));
        var written = new List<string?>();
        foreach (var id in seedB.Items)
        {
            written.Add((await a.Catalog.GetItemAsync(id, Ct))?.Description);
        }

        Log($"listed changes {changes.Count}; description text shown in any review row: {shown}");
        Log("descriptions now stored on A for B's items: " + string.Join(" | ", written.Select(w => w ?? "<null>")));
        Assert.True(shown || written.All(w => w is null || !w.Contains("GİZLİ", StringComparison.Ordinal)), "A description was written that no review row showed.");
        _ = applied;
    }
}
