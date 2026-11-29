using System.Text.Json.Nodes;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 (CHECK2-007, schema 15): the import review lists every change it would make without a conflict — record, field, current
/// value, incoming value — and applying makes only those changes. A change the review did not show (the record changed here after the
/// review) is left alone; a review screen showing an older analysis cannot apply a newer one. Two real catalogs, the production export,
/// analysis and apply path.
/// </summary>
public class ImportReviewTests
{
    private static async Task<(TestLibrary A, TestLibrary B, Seeded Seed)> PairAsync()
    {
        var a = await TestLibrary.CreateAsync();
        var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 8);
        await ImportAsync(b, await ExportAsync(a));
        await ImportAsync(a, await ExportAsync(b)); // a round trip: both sides now hold bases agreed with the other
        return (a, b, seed);
    }

    private static async Task<IReadOnlyList<SyncChange>> AllChangesAsync(TestLibrary lib, Guid importId, ConflictField? field = null)
    {
        var all = new List<SyncChange>();
        long after = 0;
        while (true)
        {
            var page = await lib.Importer().GetChangesAsync(importId, field, after, 200, Ct);
            all.AddRange(page);
            if (page.Count < 200)
            {
                return all;
            }

            after = page[^1].Seq;
        }
    }

    [Fact]
    public async Task The_review_lists_each_change_with_its_current_and_incoming_value_and_applying_makes_exactly_those()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            var before = await a.Catalog.GetItemAsync(seed.Items[1], Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[1], "B'nin yeni açıklaması", Ct);
            await b.Catalog.RenameAsync(seed.Items[2], "Yeniden adlandırıldı.pdf", Ct);
            await b.Catalog.SetFavoriteAsync([seed.Items[3]], true, Ct);
            await b.Tags.AssignAsync(seed.Work, [seed.Items[2]], Ct); // item 2 had Kırmızı only
            var package = await ExportAsync(b);
            var untouched = Dump(a, Everything);

            var review = await a.Importer().OpenAsync(package, null, Ct);

            Assert.Equal(untouched, Dump(a, Everything)); // the analysis changes nothing
            Assert.Equal(0, review.UnresolvedConflicts);
            var changes = await AllChangesAsync(a, review.Import.Id);
            Assert.Equal(review.TotalChanges, changes.Count);
            Assert.Equal(4, changes.Count);

            var description = Assert.Single(changes, c => c.Field == ConflictField.Description);
            Assert.Equal(SyncChangeKind.Update, description.Kind);
            Assert.Equal("i:" + seed.Items[1].ToString("D"), description.RecordKey);
            Assert.Equal(before!.DisplayName, description.Label);
            Assert.Equal(before.Description, description.LocalText);
            Assert.Equal("B'nin yeni açıklaması", description.IncomingText);

            var name = Assert.Single(changes, c => c.Field == ConflictField.Name);
            Assert.Equal("Yeniden adlandırıldı.pdf", name.IncomingText);
            var favorite = Assert.Single(changes, c => c.Field == ConflictField.Favorite);
            Assert.Equal(("0", "1"), (favorite.LocalText, favorite.IncomingText));
            var tags = Assert.Single(changes, c => c.Field == ConflictField.Tags);
            Assert.Equal("Kırmızı", tags.LocalText);
            Assert.Equal("İş, Kırmızı", tags.IncomingText); // names in display order
            Assert.Single(await AllChangesAsync(a, review.Import.Id, ConflictField.Tags));
            Assert.Equal(1, review.ChangeCounts[ConflictField.Description]);

            await ShowAllChangesAsync(a, review.Import.Id); // RA-03: the page has shown every listed change
            var applied = await a.Importer().ApplyReviewedAsync(review.Import.Id, review.Revision, null, Ct);

            Assert.Equal(0, applied.ChangedSinceReview);
            Assert.Equal("B'nin yeni açıklaması", (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.Description);
            Assert.Equal("Yeniden adlandırıldı.pdf", (await a.Catalog.GetItemAsync(seed.Items[2], Ct))!.DisplayName);
            Assert.True((await a.Catalog.GetItemAsync(seed.Items[3], Ct))!.IsFavorite);
            Assert.Contains((await a.Tags.GetTagsForItemAsync(seed.Items[2], Ct)), t => t.Id == seed.Work);
        }
    }

    [Fact]
    public async Task A_change_the_review_did_not_show_is_left_alone_and_reported()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            // Item 2 has Kırmızı on both sides. B adds İş; the review shows "Kırmızı → İş, Kırmızı".
            await b.Tags.AssignAsync(seed.Work, [seed.Items[2]], Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[4], "B değiştirdi", Ct);
            var review = await a.Importer().OpenAsync(await ExportAsync(b), null, Ct);
            Assert.Single(await AllChangesAsync(a, review.Import.Id, ConflictField.Tags));

            // After the review, A removes Kırmızı. Applying would now merge to {İş} without a conflict — a value nobody reviewed.
            await a.Tags.UnassignAsync(seed.Red, [seed.Items[2]], Ct);

            await ShowAllChangesAsync(a, review.Import.Id); // RA-03: the page has shown every listed change
            var applied = await a.Importer().ApplyReviewedAsync(review.Import.Id, review.Revision, null, Ct);

            Assert.Equal(1, applied.ChangedSinceReview);
            Assert.Empty(await a.Tags.GetTagsForItemAsync(seed.Items[2], Ct)); // A's own edit, nothing added
            Assert.Equal("B değiştirdi", (await a.Catalog.GetItemAsync(seed.Items[4], Ct))!.Description); // the reviewed change was made

            // The field's base did not move: the next import from B compares it again and shows the change.
            var again = await a.Importer().OpenAsync(await ExportAsync(b), null, Ct);
            Assert.True((await AllChangesAsync(a, again.Import.Id, ConflictField.Tags)).Count + again.ConflictCounts.Values.Sum(c => c.Total) > 0);
        }
    }

    [Fact]
    public async Task A_planned_change_whose_values_differ_from_the_reviewed_row_is_not_made()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await b.Catalog.SetDescriptionAsync(seed.Items[1], "İlk", Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[5], "İkinci", Ct);
            var review = await a.Importer().OpenAsync(await ExportAsync(b), null, Ct);
            var before = (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.Description;

            // The reviewed row of item 1 no longer matches what applying would write (as if the review had shown another value).
            using (var c = a.Connections.Open())
            {
                Exec(c, "UPDATE SyncImportChanges SET incoming_hash = 'x' WHERE import_id = $i AND record_key = $k",
                    ("$i", review.Import.Id.ToString("D")), ("$k", "i:" + seed.Items[1].ToString("D")));
            }

            await ShowAllChangesAsync(a, review.Import.Id); // RA-03: the page has shown every listed change
            var applied = await a.Importer().ApplyReviewedAsync(review.Import.Id, review.Revision, null, Ct);

            Assert.Equal(1, applied.ChangedSinceReview);
            Assert.Equal(before, (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.Description);
            Assert.Equal("İkinci", (await a.Catalog.GetItemAsync(seed.Items[5], Ct))!.Description);
        }
    }

    [Fact]
    public async Task A_review_screen_showing_an_older_analysis_cannot_apply_and_changes_nothing()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await b.Catalog.SetDescriptionAsync(seed.Items[1], "B", Ct);
            var shown = await a.Importer().OpenAsync(await ExportAsync(b), null, Ct);

            // Elsewhere the options change and the package is analysed again (now creating nothing, matching nothing by content).
            var newer = await a.Importer().UpdateOptionsAsync(shown.Import.Id, shown.Options with { MatchByContent = false }, null, Ct);
            Assert.True(newer.Revision > shown.Revision);
            var untouched = Dump(a, Everything);

            await Assert.ThrowsAsync<StaleReviewException>(() => a.Importer().ApplyReviewedAsync(shown.Import.Id, shown.Revision, null, Ct));

            Assert.Equal(untouched, Dump(a, Everything));
            Assert.Equal(ImportState.Review, (await a.Importer().GetReviewAsync(shown.Import.Id, Ct)).Import.State);
            await ShowAllChangesAsync(a, shown.Import.Id); // RA-03: the page shows the newer analysis
            await a.Importer().ApplyReviewedAsync(shown.Import.Id, newer.Revision, null, Ct);
            Assert.Equal("B", (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.Description);
        }
    }

    [Fact]
    public async Task A_forged_base_still_yields_a_conflict_and_never_a_listed_change()
    {
        var a = await TestLibrary.CreateAsync();
        var b = await TestLibrary.CreateAsync();
        using (a)
        using (b)
        {
            var seed = await SeedAsync(a, items: 4);
            await ImportAsync(b, await ExportAsync(a));
            await a.Catalog.SetDescriptionAsync(seed.Items[0], "A'nın yerel notu", Ct); // never exported (schema-14 ledger)
            var package = await ExportAsync(b);
            PortableMetadataTests.RewriteRecords(package, lines => lines.Select(line =>
            {
                if (!line.Contains(seed.Items[0].ToString("D"), StringComparison.Ordinal) || !line.StartsWith("{\"t\":\"item\"", StringComparison.Ordinal))
                {
                    return line;
                }

                var node = JsonNode.Parse(line)!.AsObject();
                node["desc"] = "Kötü değer";
                if (node["base"] is JsonObject bs)
                {
                    bs["desc"] = SyncHash.Text("A'nın yerel notu");
                }

                return node.ToJsonString();
            }).ToList(), null);

            var review = await a.Importer().OpenAsync(package, null, Ct);

            Assert.Contains(await AllConflictsAsync(a, review.Import.Id), c => c.Field == ConflictField.Description && c.RecordKey == "i:" + seed.Items[0].ToString("D"));
            Assert.DoesNotContain(await AllChangesAsync(a, review.Import.Id), c => c.RecordKey == "i:" + seed.Items[0].ToString("D") && c.Field == ConflictField.Description);
        }
    }
}
