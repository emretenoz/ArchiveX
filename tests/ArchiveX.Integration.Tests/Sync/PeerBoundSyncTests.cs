using System.Reflection;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sync;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Sync.SyncKit;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>
/// Check #2 final re-audit, RA-03 (CHECK2-007 residual). A stored base and an export-ledger entry are agreements with one device: a
/// package from another device cannot use them to take a value without a conflict, and two packages from different devices cannot
/// combine to do so. The review lists everything Apply writes, in full, and Apply writes a field only while it still has the value the
/// plan was made from. Real catalogs (three devices where needed), the production export, analysis and apply path; synthetic data.
/// SR-04: packages between devices are received over the authenticated LAN session (the only path where agreements count); a copied
/// file stays a file.
/// </summary>
public class PeerBoundSyncTests
{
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

    private static string Key(Guid item) => "i:" + item.ToString("D");

    /// <summary>
    /// RA-03 (1): device B merely repeats A's current value (a first package that is "the same" everywhere), which used to move A's one
    /// stored base; then device C sends another value. C never agreed on anything with A: this is a conflict, not a silent take.
    /// </summary>
    [Fact]
    public async Task A_base_agreed_with_one_device_does_not_let_another_device_take_the_value()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        var first = await ExportAsync(a);
        await ImportReceivedAsync(b, first, a);
        await ImportReceivedAsync(c, first, a);

        // A changes the value and never exports it; B (by coincidence, or on purpose) holds exactly the same value and sends it.
        await a.Catalog.SetDescriptionAsync(seed.Items[0], "A'nın değeri", Ct);
        await b.Catalog.SetDescriptionAsync(seed.Items[0], "A'nın değeri", Ct);
        var (fromB, _) = await ImportReceivedAsync(a, await ExportAsync(b), b);
        Assert.Equal(0, fromB.Counters.Conflicts);

        // C, which only ever saw A's first export, sends another value.
        await c.Catalog.SetDescriptionAsync(seed.Items[0], "C'nin değeri", Ct);
        var review = await OpenReceivedAsync(a, await ExportAsync(c), c);

        Assert.Contains(await AllConflictsAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        Assert.DoesNotContain(await AllChangesAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        Assert.Equal("A'nın değeri", (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);
    }

    /// <summary>
    /// RA-03 (1, ledger): A exported a value; a package from a device that export was not delivered to (here C, holding a copy of the
    /// same file) names that value as its base. The ledger entry is not an agreement with C: conflict.
    /// </summary>
    [Fact]
    public async Task An_export_ledger_entry_does_not_vouch_for_a_device_the_export_was_not_delivered_to()
    {
        using var a = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportAsync(c, await ExportAsync(a)); // a file anyone can copy; A does not know who reads it

        await c.Catalog.SetDescriptionAsync(seed.Items[0], "C'nin değeri", Ct);
        var review = await OpenReceivedAsync(a, await ExportAsync(c), c);

        Assert.Contains(await AllConflictsAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        Assert.DoesNotContain(await AllChangesAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
    }

    /// <summary>RA-03 (2): a new item is listed with every field Apply writes, not only its name.</summary>
    [Fact]
    public async Task A_created_item_is_listed_with_every_field_apply_writes()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 6);
        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);

        var created = Assert.Single(await AllChangesAsync(b, review.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Existence);
        Assert.Equal(SyncChangeKind.Create, created.Kind);
        Assert.NotNull(created.IncomingText);
        Assert.Contains("Açıklama 0", created.IncomingText, StringComparison.Ordinal);   // description
        Assert.Contains("Kırmızı", created.IncomingText, StringComparison.Ordinal);      // tags
        Assert.Contains("İş", created.IncomingText, StringComparison.Ordinal);
        Assert.Contains("Projeler", created.IncomingText, StringComparison.Ordinal);     // manual collections
        Assert.Contains("Canon", created.IncomingText, StringComparison.Ordinal);        // media facts
        Assert.Contains("alt", created.IncomingText, StringComparison.Ordinal);          // folder-relative location

        var withText = Assert.Single(await AllChangesAsync(b, review.Import.Id), x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Existence);
        Assert.Contains("gizli içerik metni", withText.IncomingText, StringComparison.Ordinal); // extracted text
    }

    /// <summary>RA-03 (2): a smart collection whose filter changed shows the two filters, not the same name twice.</summary>
    [Fact]
    public async Task A_smart_collection_filter_change_shows_the_real_difference()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportReceivedAsync(b, await ExportAsync(a), a);
        await ImportReceivedAsync(a, await ExportAsync(b), b);

        await a.Collections.UpdateSmartFilterAsync(seed.Smart, new ItemQuery { TagId = seed.Work }, Ct);
        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);

        var change = Assert.Single(await AllChangesAsync(b, review.Import.Id), x => x.RecordKey == "c:" + seed.Smart.ToString("D"));
        Assert.Equal(ConflictField.CollectionDefinition, change.Field);
        Assert.NotEqual(change.LocalText, change.IncomingText);
    }

    /// <summary>RA-03 (2): values are listed in full; two descriptions that differ after 500 characters do not look the same.</summary>
    [Fact]
    public async Task Long_values_are_listed_in_full()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        var prefix = new string('ç', 600);
        await a.Catalog.SetDescriptionAsync(seed.Items[1], prefix + " birinci", Ct);
        await ImportReceivedAsync(b, await ExportAsync(a), a);
        await a.Catalog.SetDescriptionAsync(seed.Items[1], prefix + " ikinci (gizli fark)", Ct);

        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);

        var change = Assert.Single(await AllChangesAsync(b, review.Import.Id), x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Description);
        Assert.Equal(prefix + " birinci", change.LocalText);
        Assert.Equal(prefix + " ikinci (gizli fark)", change.IncomingText);
    }

    /// <summary>
    /// RA-03 (2): the user edits a record here after the apply planned its batch and before the batch is written. The write compares
    /// against the planned-from value: the edit is kept and the record is reported as changed since the review.
    /// </summary>
    [Fact]
    public async Task A_local_edit_between_planning_and_writing_a_batch_is_not_overwritten()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportReceivedAsync(b, await ExportAsync(a), a);
        await ImportReceivedAsync(a, await ExportAsync(b), b);
        await a.Catalog.SetDescriptionAsync(seed.Items[1], "A'dan gelen", Ct);
        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
        Assert.Contains(await AllChangesAsync(b, review.Import.Id), x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Description);

        var target = seed.Items[1];
        var proxy = DispatchProxy.Create<ISyncCatalog, EditBeforeWriteProxy>();
        var editing = (EditBeforeWriteProxy)(object)proxy;
        editing.Target = b.Get<ISyncCatalog>();
        editing.BeforeItemsWrite = batch =>
        {
            if (batch.Items.Any(i => i.LocalId == target) && !editing.Done)
            {
                editing.Done = true;
                b.Catalog.SetDescriptionAsync(target, "B'nin son düzenlemesi", Ct).GetAwaiter().GetResult();
            }
        };
        var importer = new MetadataImportService(proxy, b.Get<IDeviceIdentityStore>(), b.Paths, b.Clock, NullLogger<MetadataImportService>.Instance);

        var applied = await importer.ApplyAsync(review.Import.Id, null, Ct);

        Assert.True(editing.Done);
        Assert.Equal("B'nin son düzenlemesi", (await b.Catalog.GetItemAsync(target, Ct))!.Description);
        Assert.True(applied.ChangedSinceReview >= 1);
    }

    /// <summary>RA-03: an export made for B is an agreement with B: B's reply takes values; the same file in C's hands vouches for nothing.</summary>
    [Fact]
    public async Task An_export_made_for_a_device_lets_only_that_devices_reply_take_values()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        using var c = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        var forB = await ExportForAsync(a, b);
        await ImportReceivedAsync(b, forB, a);
        await ImportAsync(c, forB); // the same file, copied

        await b.Catalog.SetDescriptionAsync(seed.Items[0], "B'nin değeri", Ct);
        var (fromB, _) = await ImportReceivedAsync(a, await ExportAsync(b), b);
        Assert.Equal(0, fromB.Counters.Conflicts);
        Assert.Equal("B'nin değeri", (await a.Catalog.GetItemAsync(seed.Items[0], Ct))!.Description);

        await c.Catalog.SetDescriptionAsync(seed.Items[1], "C'nin değeri", Ct);
        var review = await OpenReceivedAsync(a, await ExportAsync(c), c);
        Assert.Contains(await AllConflictsAsync(a, review.Import.Id), x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Description);
    }

    /// <summary>RA-03: a package sent to a paired device over the LAN is bound to that device; only the fields it carried.</summary>
    [Fact]
    public async Task A_package_delivered_to_a_paired_device_binds_its_values_to_that_device()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        var package = await ExportAsync(a, new ExportRequest { Categories = All & ~PortableCategories.Favorites });
        Assert.Equal(3, await a.Exporter().RecordDeliveredAsync(package, b.Identity().DeviceId, Ct));
        Assert.Equal("3|0", Dump(a, "SELECT count(*), count(favorite) FROM SyncPeerExportLedger WHERE peer = '" + b.Identity().DeviceId.ToString("D") + "'"));
        Assert.Equal(0, await b.Exporter().RecordDeliveredAsync(package, a.Identity().DeviceId, Ct)); // not B's own export
        await ImportReceivedAsync(b, package, a);

        await b.Catalog.SetDescriptionAsync(seed.Items[0], "B düzeltti", Ct);
        var back = await OpenReceivedAsync(a, await ExportAsync(b), b);

        // The description was delivered: B's edit is a listed change. Favorites were not in the delivered package: B's value (it never
        // received A's favorite) is a conflict on item 0, which A has as a favorite.
        Assert.Contains(await AllChangesAsync(a, back.Import.Id), x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Description);
        var conflicts = await AllConflictsAsync(a, back.Import.Id);
        Assert.DoesNotContain(conflicts, x => x.Field == ConflictField.Description);
        Assert.Contains(conflicts, x => x.RecordKey == Key(seed.Items[0]) && x.Field == ConflictField.Favorite);
    }

    /// <summary>RA-03: a reviewed apply makes only the listed changes the page has shown; the others keep their base and come back.</summary>
    [Fact]
    public async Task A_reviewed_apply_makes_only_shown_changes_and_the_rest_are_listed_again()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 4);
        await ImportReceivedAsync(b, await ExportAsync(a), a);
        await ImportReceivedAsync(a, await ExportAsync(b), b);
        await b.Catalog.SetDescriptionAsync(seed.Items[1], "gösterildi", Ct);
        await b.Catalog.SetDescriptionAsync(seed.Items[2], "gösterilmedi", Ct);
        var review = await OpenReceivedAsync(a, await ExportAsync(b), b);
        var changes = await AllChangesAsync(a, review.Import.Id);
        var shown = Assert.Single(changes, x => x.RecordKey == Key(seed.Items[1]));
        Assert.All(changes, x => Assert.False(x.Shown));
        await a.Importer().MarkChangesShownAsync(review.Import.Id, review.Revision, [shown.Seq], Ct);
        await Assert.ThrowsAsync<StaleReviewException>(() => a.Importer().MarkChangesShownAsync(review.Import.Id, review.Revision + 1, [shown.Seq], Ct));
        Assert.Equal(1, (await a.Importer().GetReviewAsync(review.Import.Id, Ct)).ShownChanges);

        var applied = await a.Importer().ApplyReviewedAsync(review.Import.Id, review.Revision, null, Ct);

        Assert.Equal(1, applied.NotShown);
        Assert.Equal("gösterildi", (await a.Catalog.GetItemAsync(seed.Items[1], Ct))!.Description);
        Assert.Equal("Açıklama 2", (await a.Catalog.GetItemAsync(seed.Items[2], Ct))!.Description);
        var again = await OpenReceivedAsync(a, await ExportAsync(b), b);
        Assert.Single(await AllChangesAsync(a, again.Import.Id), x => x.RecordKey == Key(seed.Items[2]) && x.Field == ConflictField.Description);
    }

    /// <summary>
    /// RA-03: what an item without a copy here takes from the package besides its user fields (locations, media facts, extracted text)
    /// is listed when it changes; an unchanged repeat is not listed again.
    /// </summary>
    [Fact]
    public async Task Placeholder_details_are_listed_when_they_change_and_not_when_repeated()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 3);
        await ImportReceivedAsync(b, await ExportAsync(a), a);
        var repeat = await OpenReceivedAsync(b, await ExportAsync(a), a);
        Assert.DoesNotContain(await AllChangesAsync(b, repeat.Import.Id), x => x.Field == ConflictField.Details);
        await b.Importer().DiscardAsync(repeat.Import.Id, Ct);

        using (var conn = a.Connections.Open())
        {
            Exec(conn, "UPDATE Metadata SET value = 'yeni çıkarılan metin' WHERE item_id = $id AND key = 'content.text'", ("$id", seed.Items[1].ToString("D")));
        }

        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);
        var details = Assert.Single(await AllChangesAsync(b, review.Import.Id), x => x.Field == ConflictField.Details);
        Assert.Equal(Key(seed.Items[1]), details.RecordKey);
        Assert.Contains("yeni çıkarılan metin", details.IncomingText, StringComparison.Ordinal);
        Assert.Contains("gizli içerik metni", details.LocalText, StringComparison.Ordinal); // RA-03 residual: the value it replaces
        await ShowAllChangesAsync(b, review.Import.Id);
        await b.Importer().ApplyReviewedAsync(review.Import.Id, review.Revision, null, Ct);
        Assert.Equal("yeni çıkarılan metin", Dump(b, "SELECT value FROM Metadata WHERE key = 'content.text' AND item_id = '" + seed.Items[1].ToString("D") + "'"));
    }

    /// <summary>RA-03: a line break inside a value cannot make it look like another field of a new record.</summary>
    [Fact]
    public async Task A_multi_line_value_cannot_fake_another_field_line()
    {
        using var a = await TestLibrary.CreateAsync();
        using var b = await TestLibrary.CreateAsync();
        var seed = await SeedAsync(a, items: 2);
        await a.Catalog.SetDescriptionAsync(seed.Items[1], "ilk satır\nTags: Sahte\r\nFavorite: 1", Ct);
        var review = await OpenReceivedAsync(b, await ExportAsync(a), a);

        var created = Assert.Single(await AllChangesAsync(b, review.Import.Id), x => x.RecordKey == Key(seed.Items[1]) && x.Field == ConflictField.Existence);
        var keys = ReviewText.Parse(created.IncomingText!).Where(l => l.Key is not null).Select(l => l.Key).ToList();
        Assert.Single(keys, k => k == ReviewText.Favorite);
        Assert.DoesNotContain(ReviewText.Tags, keys); // item 1 has no tags; "Tags: Sahte" is part of the description
        Assert.Contains("\n    Tags: Sahte", created.IncomingText, StringComparison.Ordinal);
    }

    /// <summary>Passes every call through; runs a callback just before a batch with item changes is written.</summary>
    public class EditBeforeWriteProxy : DispatchProxy
    {
        public ISyncCatalog Target { get; set; } = null!;

        public Action<ImportBatch>? BeforeItemsWrite { get; set; }

        public bool Done { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(ISyncCatalog.ApplyBatchAsync) && args?[1] is ImportBatch batch)
            {
                BeforeItemsWrite?.Invoke(batch);
            }

            try
            {
                return targetMethod.Invoke(Target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }
}
