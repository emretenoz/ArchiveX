using ArchiveX.Application.Sources;
using ArchiveX.Application.Sync;
using ArchiveX.Application.Catalog;
using ArchiveX.Tests.Support;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Phase 16 acceptance criterion 2: conflicts are never resolved silently and no edit is lost without being shown. Two real catalogs act
/// as two devices; every scenario goes through the production export, analysis, review and apply path. SR-04: the devices are paired
/// and their packages are received over the authenticated LAN session (a package opened from a file uses no agreement; see
/// <see cref="PackageTrustTests"/>).
/// </summary>
public class SyncConflictTests
{
    private static async Task<(TestLibrary A, TestLibrary B, Seeded Seed)> PairAsync()
    {
        var a = await TestLibrary.CreateAsync();
        var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 12);
        await ImportReceivedAsync(b, await ExportForAsync(a, b), a); // RA-03/SR-04: made for B and received from A over the LAN
        return (a, b, seed);
    }

    [Fact]
    public async Task An_edit_on_one_side_only_is_taken_without_a_conflict_in_both_directions()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetDescriptionAsync(seed.Items[0], "A yazdı", Ct);
            var (review, applied) = await ImportReceivedAsync(b, await ExportAsync(a), a);
            Assert.Equal(0, review.Counters.Conflicts);
            Assert.Equal("A yazdı", (await b.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);
            Assert.True(applied.FieldsTakenIncoming >= 1);

            // The way back: B edits, A (unchanged since its export) takes it — A knows the base from B's package.
            await b.Catalog.RenameAsync(seed.Items[1], "B adı.pdf", Ct);
            var (back, _) = await ImportReceivedAsync(a, await ExportAsync(b), b);
            Assert.Equal(0, back.Counters.Conflicts);
            Assert.Equal("B adı.pdf", (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.DisplayName);
            Assert.Equal("A yazdı", (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);
        }
    }

    [Fact]
    public async Task Concurrent_edits_are_a_conflict_that_must_be_resolved_and_keep_local_is_remembered()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetDescriptionAsync(seed.Items[2], "A sürümü", Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[2], "B sürümü", Ct);
            var package = await ExportForAsync(a, b); // RA-03: delivered to B, so B's reply below is an agreement A can trust
            var review = await OpenReceivedAsync(b, package, a);

            var conflicts = await AllConflictsAsync(b, review.Import.Id);
            var conflict = Assert.Single(conflicts);
            Assert.Equal(ConflictField.Description, conflict.Field);
            Assert.Equal(ConflictKind.BothChanged, conflict.Kind);
            Assert.Equal("B sürümü", conflict.LocalText);
            Assert.Equal("A sürümü", conflict.IncomingText);
            Assert.False(review.CanApply);

            // Applying with an open conflict is refused and changes nothing.
            var before = Dump(b, Everything);
            await Assert.ThrowsAsync<InvalidOperationException>(() => b.Importer().ApplyAsync(review.Import.Id, null, Ct));
            Assert.Equal(before, Dump(b, Everything));

            await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.KeepLocal, null, [conflict.Seq], false, Ct);
            var applied = await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
            Assert.Equal(1, applied.ConflictsApplied);
            Assert.Equal("B sürümü", (await b.Catalog.GetItemAsync(seed.Items[2], Ct))!.Description);

            // The decision is remembered: the same package again shows no conflict, and B's value reaches A without one.
            var again = await OpenReceivedAsync(b, package, a);
            Assert.Equal(0, again.Counters.Conflicts);
            await b.Importer().DiscardAsync(again.Import.Id, Ct);
            var (toA, _) = await ImportReceivedAsync(a, await ExportAsync(b), b);
            Assert.Equal(0, toA.Counters.Conflicts);
            Assert.Equal("B sürümü", (await a.Catalog.GetItemAsync(seed.Items[2], Ct))!.Description);
        }
    }

    [Fact]
    public async Task Accept_incoming_replaces_only_the_conflicting_field()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetDescriptionAsync(seed.Items[3], "A", Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[3], "B", Ct);
            await b.Catalog.SetFavoriteAsync([seed.Items[3]], true, Ct); // B-only change on another field of the same item
            var (_, applied) = await ImportReceivedAsync(b, await ExportAsync(a), a, ConflictResolution.AcceptIncoming);
            var item = (await b.Catalog.GetItemAsync(seed.Items[3], Ct))!;
            Assert.Equal("A", item.Description);
            Assert.True(item.IsFavorite);
            Assert.Equal(1, applied.ConflictsApplied);
        }
    }

    [Fact]
    public async Task Independent_tag_changes_on_both_sides_merge_without_a_conflict()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            var item = seed.Items[1]; // has no tags in the seed (odd index, not a multiple of 3)
            var aTag = await a.Tags.CreateAsync("A etiketi", null, Ct);
            await a.Tags.AssignAsync(aTag.Id, [item], Ct);
            await b.Tags.AssignAsync(seed.Work, [item], Ct);

            var (review, applied) = await ImportReceivedAsync(b, await ExportAsync(a), a);

            Assert.Equal(0, review.Counters.Conflicts);
            Assert.Equal(1, applied.FieldsMerged);
            var names = (await b.Tags.GetTagsForItemAsync(item, Ct)).Select(t => t.Name).Order().ToList();
            Assert.Equal(["A etiketi", "İş"], names);
        }
    }

    [Fact]
    public async Task A_tag_removed_on_one_side_and_kept_on_the_other_is_removed_by_merge_and_an_add_survives()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            var item = seed.Items[0]; // Kırmızı and İş
            await a.Tags.UnassignAsync(seed.Red, [item], Ct);
            var extra = await b.Tags.CreateAsync("B etiketi", null, Ct);
            await b.Tags.AssignAsync(extra.Id, [item], Ct);
            await ImportReceivedAsync(b, await ExportAsync(a), a);
            var names = (await b.Tags.GetTagsForItemAsync(item, Ct)).Select(t => t.Name).Order().ToList();
            Assert.Equal(["B etiketi", "İş"], names);
        }
    }

    [Fact]
    public async Task Different_tag_sets_without_a_common_base_are_a_conflict_with_a_merge_option()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        await ImportReceivedAsync(b, await ExportAsync(a), a);
        // Forget the base on B (as if B had the item by other means) and give it a different tag set.
        using (var c = b.Connections.Open())
        {
            Exec(c, "DELETE FROM SyncItemState");
            Exec(c, "DELETE FROM SyncPeerItemState"); // RA-03: the bases used for comparison are kept per peer
        }

        var other = await b.Tags.CreateAsync("Diğer", null, Ct);
        await b.Tags.AssignAsync(other.Id, [seed.Items[0]], Ct);
        await b.Tags.UnassignAsync(seed.Red, [seed.Items[0]], Ct);
        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
        var conflict = Assert.Single(await AllConflictsAsync(b, review.Import.Id), c => c.Field == ConflictField.Tags);
        Assert.Equal(ConflictKind.NoCommonBase, conflict.Kind);
        Assert.True(conflict.CanMerge);
        await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.Merge, null, [conflict.Seq], false, Ct);
        await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.KeepLocal, null, null, onlyUnresolved: true, Ct);
        await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
        var names = (await b.Tags.GetTagsForItemAsync(seed.Items[0], Ct)).Select(t => t.Name).Order().ToList();
        Assert.Equal(["Diğer", "İş", "Kırmızı"], names);
    }

    [Fact]
    public async Task Favorites_and_collection_changes_follow_the_same_rules()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetFavoriteAsync([seed.Items[1]], true, Ct);
            await a.Collections.AddItemsAsync(seed.Child, [seed.Items[11]], Ct);
            await b.Collections.RemoveItemsAsync(seed.Parent, [seed.Items[0]], Ct);
            await ImportReceivedAsync(b, await ExportAsync(a), a);
            Assert.True((await b.Catalog.GetItemAsync(seed.Items[1], Ct))!.IsFavorite);
            var cols = (await b.Collections.GetCollectionsForItemAsync(seed.Items[11], Ct)).Select(c => c.Id).ToList();
            Assert.Contains(seed.Child, cols);
            Assert.DoesNotContain(seed.Parent, (await b.Collections.GetCollectionsForItemAsync(seed.Items[0], Ct)).Select(c => c.Id));
        }
    }

    [Fact]
    public async Task An_older_package_after_a_newer_one_is_stale_and_changes_nothing()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetDescriptionAsync(seed.Items[4], "v1", Ct);
            var older = await ExportAsync(a);
            await a.Catalog.SetDescriptionAsync(seed.Items[4], "v2", Ct);
            var newer = await ExportAsync(a);
            await ImportReceivedAsync(b, newer, a);
            var before = Dump(b, UserMetadata);

            var (review, applied) = await ImportReceivedAsync(b, older, a);

            Assert.Equal(0, review.Counters.Conflicts);
            Assert.Equal(12, applied.ItemsStale);
            Assert.Equal("v2", (await b.Catalog.GetItemAsync(seed.Items[4], Ct))!.Description);
            Assert.Equal(before, Dump(b, UserMetadata));
        }
    }

    [Fact]
    public async Task Packages_imported_in_reverse_order_from_two_devices_end_in_the_same_state()
    {
        using var origin = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(origin, items: 6);
        var basePackage = await ExportAsync(origin);
        using var x = await TestLibrary.CreateAsync();
        using var y = await TestLibrary.CreateAsync();
        await ImportReceivedAsync(x, basePackage, origin);
        await ImportReceivedAsync(y, basePackage, origin);

        // RA-03: a base is an agreement with one device. Both receivers first agree with x and y (their unchanged state), so a later
        // edit from either is one-sided; without that agreement it is a conflict, whatever another device agreed on.
        var x0 = await ExportAsync(x);
        var y0 = await ExportAsync(y);
        await x.Catalog.SetDescriptionAsync(seed.Items[0], "x", Ct);
        await y.Catalog.SetFavoriteAsync([seed.Items[1]], true, Ct);
        var fromX = await ExportAsync(x);
        var fromY = await ExportAsync(y);

        using var first = await TestLibrary.CreateAsync();
        using var second = await TestLibrary.CreateAsync();
        await ImportReceivedAsync(first, basePackage, origin);
        await ImportReceivedAsync(second, basePackage, origin);
        foreach (var lib in new[] { first, second })
        {
            var (fromX0, _) = await ImportReceivedAsync(lib, x0, x);
            var (fromY0, _) = await ImportReceivedAsync(lib, y0, y);
            Assert.Equal(0, fromX0.Counters.Conflicts + fromY0.Counters.Conflicts);
        }

        await ImportReceivedAsync(first, fromX, x);
        await ImportReceivedAsync(first, fromY, y);
        await ImportReceivedAsync(second, fromY, y);
        await ImportReceivedAsync(second, fromX, x);

        Assert.Equal(Dump(first, UserMetadata), Dump(second, UserMetadata));
        Assert.Equal("x", (await first.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);
        Assert.True((await first.Catalog.GetItemAsync(seed.Items[1], Ct))!.IsFavorite);
    }

    [Fact]
    public async Task A_tag_deleted_there_and_changed_here_is_a_conflict_and_deletions_are_off_by_default()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Tags.DeleteAsync(seed.Red, Ct);
            await a.Tags.DeleteAsync(seed.Work, Ct);
            await b.Tags.SetColorAsync(seed.Red, "#123456", Ct); // changed here since the last agreement

            var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
            var conflict = Assert.Single(await AllConflictsAsync(b, review.Import.Id), c => c.Field == ConflictField.Existence);
            Assert.Equal(ConflictKind.DeletedThereChangedHere, conflict.Kind);
            Assert.True(review.Counters.DeletionsOffered >= 1); // the unchanged tag "İş": offered, not applied by default

            await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.KeepLocal, null, null, false, Ct);
            await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
            var names = (await b.Tags.ListAsync(Ct)).Select(t => t.Name).ToList();
            Assert.Contains("Kırmızı", names);
            Assert.Contains("İş", names);

            // With deletions switched on, the unchanged tag goes; the one changed here still needs a decision.
            var next = await OpenReceivedAsync(b, await ExportAsync(a), a);
            next = await b.Importer().UpdateOptionsAsync(next.Import.Id, next.Options with { ApplyDeletions = true }, null, Ct);
            await b.Importer().ResolveAsync(next.Import.Id, ConflictResolution.KeepLocal, null, null, false, Ct);
            await b.Importer().ApplyAsync(next.Import.Id, null, Ct);
            names = (await b.Tags.ListAsync(Ct)).Select(t => t.Name).ToList();
            Assert.DoesNotContain("İş", names);
        }
    }

    [Fact]
    public async Task A_collection_deleted_here_but_changed_there_asks_before_it_is_recreated()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await b.Collections.DeleteAsync(seed.Child, Ct);
            await a.Collections.RenameAsync(seed.Child, "2026 (yeni)", Ct);
            var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
            var conflict = Assert.Single(await AllConflictsAsync(b, review.Import.Id), c => c.Field == ConflictField.Existence);
            Assert.Equal(ConflictKind.DeletedHereChangedThere, conflict.Kind);
            await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.AcceptIncoming, null, null, false, Ct);
            await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
            Assert.Equal("2026 (yeni)", (await b.Collections.GetAsync(seed.Child, Ct))!.Name);
        }
    }

    [Fact]
    public async Task An_item_deleted_there_is_offered_for_the_trash_never_deleted()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            using (var c = a.Connections.Open())
            {
                Exec(c, "DELETE FROM FileLocations WHERE item_id = $id", ("$id", seed.Items[5].ToString("D")));
                Exec(c, "DELETE FROM LibraryItems WHERE id = $id", ("$id", seed.Items[5].ToString("D")));
            }

            var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
            Assert.Equal(1, review.Counters.DeletionsOffered);
            review = await b.Importer().UpdateOptionsAsync(review.Import.Id, review.Options with { ApplyDeletions = true }, null, Ct);
            await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
            var item = await b.Catalog.GetItemAsync(seed.Items[5], Ct);
            Assert.NotNull(item); // still in the catalog
            Assert.NotNull(item.TrashedUtc); // in the reversible Trash
        }
    }

    [Fact]
    public async Task A_record_changed_after_the_review_is_left_alone_and_reported()
    {
        var (a, b, seed) = await PairAsync();
        using (a)
        using (b)
        {
            await a.Catalog.SetDescriptionAsync(seed.Items[6], "A", Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[6], "B", Ct);
            var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
            await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.AcceptIncoming, null, null, false, Ct);
            await b.Catalog.SetDescriptionAsync(seed.Items[6], "B, after the review", Ct);

            var applied = await b.Importer().ApplyAsync(review.Import.Id, null, Ct);

            Assert.Equal(1, applied.ChangedSinceReview);
            Assert.Equal("B, after the review", (await b.Catalog.GetItemAsync(seed.Items[6], Ct))!.Description);
        }
    }

    [Fact]
    public async Task Tags_with_the_same_name_are_matched_and_differences_in_color_are_shown()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        await SeedAsync(a, items: 3);
        await b.Tags.CreateAsync("kırmızı", "#0000FF", Ct); // same name (case-insensitive), other color, other id
        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
        Assert.Equal(1, review.Counters.TagsMatchedByName);
        var conflict = Assert.Single(await AllConflictsAsync(b, review.Import.Id), c => c.Field == ConflictField.TagDefinition);
        Assert.Equal(ConflictKind.NoCommonBase, conflict.Kind);
        await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.KeepLocal, null, null, false, Ct);
        await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
        var tags = await b.Tags.ListAsync(Ct);
        var red = Assert.Single(tags, t => t.Name is "kırmızı" or "Kırmızı");
        Assert.Equal("#0000FF", red.Color);
        Assert.Equal(2, (await b.Tags.CountItemsAsync(Ct))[red.Id]); // items of A's "Kırmızı" carry B's tag
    }

    [Fact]
    public async Task A_mapped_folder_matches_existing_items_instead_of_creating_copies()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 8);
        // B has the same files under a different folder (another drive letter or profile in real life), catalogued with its own ids.
        var bRoot = b.Directory.Combine("E-Archive");
        Directory.CreateDirectory(bRoot);
        var bSource = await b.Get<ISourceService>().RegisterAsync(bRoot, "Archive", Ct);
        for (var i = 0; i < 8; i++)
        {
            var name = i % 3 == 0 ? $"Fotoğraf {i:00}.jpg" : $"Belge {i:00}.pdf";
            await b.Catalog.AddItemAsync(new NewLibraryItem(name, 1000 + i),
                new NewReferencedLocation(Path.Combine(bRoot, i % 4 == 0 ? "alt" : string.Empty, name), 1000 + i) { SourceId = bSource.Id }, Ct);
        }

        var package = await ExportAsync(a);
        var review = await OpenReceivedAsync(b, package, a);
        Assert.Equal(8, review.Counters.ItemsCreated); // without a mapping nothing is assumed: metadata-only entries would be created
        var foreign = Assert.Single(review.Sources);
        review = await b.Importer().UpdateOptionsAsync(review.Import.Id, review.Options with { SourceMap = new Dictionary<Guid, Guid> { [foreign.Source.Id] = bSource.Id } }, null, Ct);
        Assert.Equal(0, review.Counters.ItemsCreated);
        Assert.Equal(8, review.Counters.ItemsMatchedByLocation);
        await b.Importer().ResolveAsync(review.Import.Id, ConflictResolution.AcceptIncoming, null, null, false, Ct);
        await b.Importer().ApplyAsync(review.Import.Id, null, Ct);
        Assert.Equal("8", Dump(b, "SELECT count(*) FROM LibraryItems"));
        Assert.Equal("4", Dump(b, $"SELECT count(*) FROM ItemTags WHERE tag_id = '{seed.Red:D}'"));

        // The mapping is remembered for the next package of that device; nothing was scanned or registered.
        var next = await OpenReceivedAsync(b, await ExportAsync(a), a);
        Assert.Equal(bSource.Id, Assert.Single(next.Sources).MappedTo);
        Assert.Equal("1", Dump(b, "SELECT count(*) FROM Sources"));
    }

    [Fact]
    public async Task An_interrupted_apply_resumes_from_its_cursor_with_the_same_result()
    {
        using var a = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 1600); // four batches
        var package = await ExportAsync(a);

        using var reference = await TestLibrary.CreateAsync();
        await ImportAsync(reference, package);

        var dir = new TestDirectory();
        var b = await TestLibrary.CreateAsync(dir);
        var review = await OpenReceivedAsync(b, package, a);
        var batches = 0;
        b.Importer().AfterBatchHook = _ =>
        {
            if (++batches == 2)
            {
                throw new SimulatedCrashException();
            }
        };
        await Assert.ThrowsAsync<SimulatedCrashException>(() => b.Importer().ApplyAsync(review.Import.Id, null, Ct));
        b.CloseKeepingFiles(); // like a killed process: no cleanup ran

        using var restarted = await TestLibrary.CreateAsync(dir);
        Assert.Equal(1, await restarted.Importer().RecoverInterruptedAsync(Ct));
        var import = Assert.Single(await restarted.Importer().ListAsync(10, Ct));
        Assert.Equal(ImportState.Interrupted, import.State);
        Assert.True(import.Cursor > 0);
        var partial = long.Parse(Dump(restarted, "SELECT count(*) FROM LibraryItems"), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(partial, 1, 1599);

        var applied = await restarted.Importer().ApplyAsync(import.Id, null, Ct);

        Assert.Equal(1600, applied.ItemsCreated);
        Assert.Equal(Dump(reference, UserMetadata), Dump(restarted, UserMetadata));
        _ = seed;
        dir.Dispose();
    }

    private sealed class SimulatedCrashException : Exception
    {
    }
}
