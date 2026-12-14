using System.Text.Json.Nodes;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 safety re-audit, SR-04 / SR-05 and RA-03 residuals. A metadata <i>file</i> is unauthenticated whatever device id it names:
/// it never uses or moves an agreement with that device, and every difference from a local value is a conflict the user decides. Only
/// a package received over an authenticated LAN session (the receive path checked the sender against the paired device) may use the
/// agreements with that device. The review shows every field Apply writes and nothing else is written. Real catalogs, the production
/// export, analysis and apply path; synthetic data.
/// </summary>
public class PackageTrustTests
{
    private static string Key(Guid item) => "i:" + item.ToString("D");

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

    private const string Agreements = """
        SELECT 'peer', item_id, peer, coalesce(name_hash, ''), coalesce(desc_hash, ''), coalesce(details_hash, ''), origin_seq FROM SyncPeerItemState
        UNION ALL SELECT 'obj', record_key, peer, hash, NULL, NULL, origin_seq FROM SyncPeerObjectState
        UNION ALL SELECT 'state', item_id, origin, coalesce(name_hash, ''), coalesce(desc_hash, ''), NULL, origin_seq FROM SyncItemState
        UNION ALL SELECT 'ledger', item_id, peer, coalesce(name_hash, ''), coalesce(desc_hash, ''), NULL, NULL FROM SyncPeerExportLedger
        ORDER BY 1, 2, 3
        """;

    /// <summary>
    /// SR-04: A and B agreed (an export made for B, B's reply). B's next package arrives as a file: the file cannot prove it comes from
    /// B, so B's changed description is a conflict, and applying it moves none of the agreements.
    /// </summary>
    [Fact]
    public async Task A_file_from_a_device_with_an_agreement_asks_and_moves_no_agreement()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportAsync(b, await ExportForAsync(a, b));
        await ImportAsync(a, await ExportAsync(b));
        var before = Dump(a, Agreements);

        await b.Catalog.SetDescriptionAsync(seed.Items[0], "B'nin yeni değeri", Ct);
        var review = await a.Importer().OpenAsync(await ExportAsync(b), null, Ct);

        Assert.Contains(await AllConflictsAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        Assert.DoesNotContain(await AllChangesAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        await a.Importer().ResolveAsync(review.Import.Id, ConflictResolution.KeepLocal, null, null, false, Ct);
        await a.Importer().ApplyAsync(review.Import.Id, null, Ct);
        Assert.Equal("Açıklama 0", (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);
        Assert.Equal(before, Dump(a, Agreements));
    }

    /// <summary>
    /// SR-04: trust comes from how the package arrived. The same package from paired B is a listed change when the LAN session received
    /// it from B (also after a new analysis), and a conflict when it is opened from a file.
    /// </summary>
    [Fact]
    public async Task Only_a_package_received_from_the_authenticated_sender_uses_the_agreement()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportReceivedAsync(b, await ExportForAsync(a, b), a);
        await ImportReceivedAsync(a, await ExportAsync(b), b);
        await b.Catalog.SetDescriptionAsync(seed.Items[0], "B'nin yeni değeri", Ct);
        var package = await ExportAsync(b);

        var received = await OpenReceivedAsync(a, package, b);
        Assert.True(received.PeerAuthenticated);
        Assert.Contains(await AllChangesAsync(a, received.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        Assert.Equal(0, received.UnresolvedConflicts);
        var again = await a.Importer().UpdateOptionsAsync(received.Import.Id, received.Options with { MatchByContent = false }, null, Ct);
        Assert.True(again.PeerAuthenticated); // kept from the import record, not from the caller's options
        Assert.Contains(await AllChangesAsync(a, again.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        await a.Importer().DiscardAsync(received.Import.Id, Ct);

        var file = await a.Importer().OpenAsync(package, null, Ct);
        Assert.False(file.PeerAuthenticated);
        Assert.Contains(await AllConflictsAsync(a, file.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
    }

    /// <summary>SR-04: a package that the session received must have been written by the authenticated sender, or it is refused.</summary>
    [Fact]
    public async Task A_received_package_written_by_another_device_is_refused_and_changes_nothing()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        await SeedAsync(c, items: 3);
        var fromC = await ExportAsync(c);
        var before = Dump(a, Everything);

        await Assert.ThrowsAsync<PortablePackageException>(() => OpenReceivedAsync(a, fromC, b));

        Assert.Equal(before, Dump(a, Everything));
        Assert.Empty(await a.Importer().ListAsync(10, Ct));
    }

    /// <summary>
    /// SR-05: the item records carry a description, a favorite flag, media facts and extracted text, but the manifest does not list
    /// those categories. Whatever Apply stores on a created item is in its review row, and no more.
    /// </summary>
    [Fact]
    public async Task A_created_item_stores_only_what_its_review_row_shows_when_categories_are_left_out()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seedB = await SeedAsync(b, items: 3);
        var package = await ExportAsync(b);
        PortableMetadataTests.RewriteRecords(package,
            lines => lines.Select(l =>
            {
                if (!l.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal))
                {
                    return l;
                }

                var node = JsonNode.Parse(l)!.AsObject();
                node["desc"] = "GİZLİ AÇIKLAMA";
                node["fav"] = true;
                node["media"] ??= new JsonObject { ["format"] = "JPEG", ["cameraMake"] = "GizliKamera" };
                node["content"] ??= "gizli metin";
                return node.ToJsonString();
            }).ToList(),
            m =>
            {
                var manifest = JsonNode.Parse(m)!.AsObject();
                manifest["categories"] = new JsonArray("tags", "collections", "smartCollections", "locations", "tombstones");
                return manifest.ToJsonString();
            });

        var (review, _) = await ImportAsync(a, package);

        var changes = await AllChangesAsync(a, review.Import.Id);
        foreach (var id in seedB.Items)
        {
            var row = Assert.Single(changes, c => c.RecordKey == Key(id) && c.Field == ConflictField.Existence);
            var shown = row.IncomingText ?? string.Empty;
            var item = (await a.Catalog.GetItemAsync(id, Ct))!;
            if (item.Description is { } description)
            {
                Assert.Contains(description, shown, StringComparison.Ordinal);
            }

            var favoriteLine = ReviewText.Parse(shown).Single(l => l.Key == ReviewText.Favorite).Value;
            Assert.Equal(item.IsFavorite ? "1" : "0", favoriteLine);
            var media = Dump(a, "SELECT coalesce(camera_make, '') || '/' || coalesce(format, '') FROM MediaInfo WHERE item_id = '" + id.ToString("D") + "'");
            if (media.Length > 0)
            {
                Assert.Contains(media.Split('/')[1], shown, StringComparison.Ordinal);
            }

            var text = Dump(a, "SELECT value FROM Metadata WHERE key = 'content.text' AND item_id = '" + id.ToString("D") + "'");
            if (text.Length > 0)
            {
                Assert.Contains(text, shown, StringComparison.Ordinal);
            }
        }

        Assert.DoesNotContain(seedB.Items, id => Dump(a, "SELECT description FROM LibraryItems WHERE id = '" + id.ToString("D") + "'").Contains("GİZLİ", StringComparison.Ordinal));
    }

    /// <summary>
    /// RA-03 residual: details an item without a copy here already has (here its extracted text) are replaced by a package; the review
    /// row shows the value it replaces, not only the new one.
    /// </summary>
    [Fact]
    public async Task Replacing_placeholder_details_shows_the_values_they_replace()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        await ImportAsync(b, await ExportAsync(a));
        using (var conn = a.Connections.Open())
        {
            Exec(conn, "UPDATE Metadata SET value = 'yeni çıkarılan metin' WHERE item_id = $id AND key = 'content.text'", ("$id", seed.Items[1].ToString("D")));
        }

        var review = await b.Importer().OpenAsync(await ExportAsync(a), null, Ct);

        var rows = (await AllChangesAsync(b, review.Import.Id)).Where(x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Details).Select(x => x.LocalText)
            .Concat((await AllConflictsAsync(b, review.Import.Id)).Where(x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Details).Select(x => x.LocalText))
            .ToList();
        var local = Assert.Single(rows);
        Assert.NotNull(local);
        Assert.Contains("gizli içerik metni", local, StringComparison.Ordinal);
    }

    /// <summary>
    /// TV-01 (tag side): a file cannot plant a tag id mapping either. The file carries B's real new tag id under the name of A's own tag;
    /// matching it by name for that one review is fine, but A must not remember "B's tag is A's tag", or B's next genuine package would
    /// tag A's items with A's private tag instead of creating B's tag.
    /// </summary>
    [Fact]
    public async Task A_file_cannot_plant_a_tag_mapping_that_a_later_genuine_package_follows()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        await ImportReceivedAsync(b, await ExportForAsync(a, b), a);
        await ImportReceivedAsync(a, await ExportForAsync(b, a), b);
        var privateTag = await a.Tags.CreateAsync("Özel", null, Ct);
        var holiday = await b.Tags.CreateAsync("Tatil", null, Ct);
        await b.Tags.AssignAsync(holiday.Id, [seed.Items[2]], Ct);

        var file = await ExportAsync(b);
        PortableMetadataTests.RewriteRecords(file, lines => lines
            .Select(line => line.StartsWith("{\"t\":\"tag\"", StringComparison.Ordinal) && line.Contains(holiday.Id.ToString("D"), StringComparison.OrdinalIgnoreCase)
                ? JsonNode.Parse(line)!.AsObject() is var node && (node["name"] = "Özel") is not null ? node.ToJsonString() : line
                : line).ToList(), null);
        await ImportAsync(a, file, ConflictResolution.KeepLocal);
        Assert.Equal("0", Dump(a, $"SELECT count(*) FROM SyncIdMap WHERE foreign_id = '{holiday.Id:D}'"));

        await b.Tags.AssignAsync(holiday.Id, [seed.Items[1]], Ct);
        await ImportReceivedAsync(a, await ExportForAsync(b, a), b, ConflictResolution.KeepLocal);

        var names = (await a.Tags.GetTagsForItemAsync(seed.Items[1], Ct)).Select(t => t.Name).ToList();
        Assert.DoesNotContain("Özel", names);
        Assert.Equal("Özel", (await a.Tags.ListAsync(Ct)).Single(t => t.Id == privateTag.Id).Name);
    }
}
