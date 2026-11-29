using System.Globalization;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Sync;
using ArchiveX.Domain.Library;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Integration.Tests.Sync;

/// <summary>Real libraries (SQLite file, migrations, production sync services) standing in for two devices. Synthetic data only.</summary>
internal static class SyncKit
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static MetadataExportService Exporter(this TestLibrary lib) => lib.Get<MetadataExportService>();

    public static MetadataImportService Importer(this TestLibrary lib) => lib.Get<MetadataImportService>();

    public static DeviceIdentity Identity(this TestLibrary lib) => lib.Get<IDeviceIdentityStore>().GetIdentity();

    public static PortableCategories All => PortableCategories.Default | PortableCategories.Media | PortableCategories.MediaLocation
        | PortableCategories.ContentText | PortableCategories.FolderPaths;

    /// <summary>A catalog with a registered folder, nested collections, a smart collection, colored tags, favorites, descriptions,
    /// media facts (with a location) and extracted text.</summary>
    public static async Task<Seeded> SeedAsync(TestLibrary lib, int items = 30)
    {
        var root = lib.Directory.Combine("Arşiv");
        Directory.CreateDirectory(root);
        var source = await lib.Get<ISourceService>().RegisterAsync(root, "Arşiv", Ct);
        var ids = new List<Guid>();
        for (var i = 0; i < items; i++)
        {
            lib.Clock.UtcNow = lib.Clock.UtcNow.AddSeconds(1);
            var name = i % 3 == 0 ? $"Fotoğraf {i:00}.jpg" : $"Belge {i:00}.pdf";
            var item = await lib.Catalog.AddItemAsync(
                new NewLibraryItem(name, 1000 + i) { Description = i % 2 == 0 ? $"Açıklama {i}" : null },
                new NewReferencedLocation(Path.Combine(root, i % 4 == 0 ? "alt" : string.Empty, name), 1000 + i) { SourceId = source.Id, LastWriteUtc = TestLibrary.Start }, Ct);
            ids.Add(item.Id);
        }

        var red = await lib.Tags.CreateAsync("Kırmızı", "#FF0000", Ct);
        var work = await lib.Tags.CreateAsync("İş", null, Ct);
        var unused = await lib.Tags.CreateAsync("Boş", "#00FF00", Ct);
        await lib.Tags.AssignAsync(red.Id, ids.Where((_, i) => i % 2 == 0).ToList(), Ct);
        await lib.Tags.AssignAsync(work.Id, ids.Where((_, i) => i % 3 == 0).ToList(), Ct);
        var parent = await lib.Collections.CreateAsync("Projeler", null, "Üst", Ct);
        var child = await lib.Collections.CreateAsync("2026", parent.Id, null, Ct);
        await lib.Collections.AddItemsAsync(parent.Id, ids.Take(5).ToList(), Ct);
        await lib.Collections.AddItemsAsync(child.Id, ids.Skip(3).Take(6).ToList(), Ct);
        var smart = await lib.Collections.CreateSmartAsync("Kırmızılar", new ItemQuery { TagId = red.Id }, null, null, Ct);
        await lib.Catalog.SetFavoriteAsync(ids.Where((_, i) => i % 5 == 0).ToList(), true, Ct);

        using (var c = lib.Connections.Open())
        {
            Exec(c, "INSERT OR REPLACE INTO Settings (key, value) VALUES ('media.location.store', '1')");
            Exec(c, """
                INSERT INTO MediaInfo (item_id, state, stamp, analyzed_utc, category, format, width, height, camera_make, camera_model, has_location, latitude, longitude, title)
                VALUES ($id, 0, 'm1|x', 1, 1, 'JPEG', 4000, 3000, 'Canon', 'EOS', 1, 41.0, 29.0, 'Başlık')
                """, ("$id", ids[0].ToString("D")));
            Exec(c, "INSERT INTO Metadata (item_id, key, value) VALUES ($id, 'content.text', 'gizli içerik metni')", ("$id", ids[1].ToString("D")));
        }

        return new Seeded(source.Id, root, ids, red.Id, work.Id, unused.Id, parent.Id, child.Id, smart.Id);
    }

    public sealed record Seeded(Guid SourceId, string Root, List<Guid> Items, Guid Red, Guid Work, Guid Unused, Guid Parent, Guid Child, Guid Smart);

    public static async Task<string> ExportAsync(TestLibrary lib, ExportRequest? request = null, string? name = null)
    {
        var path = lib.Directory.Combine((name ?? "export-" + Guid.NewGuid().ToString("N")[..6]) + PortableFormat.FileExtension);
        await lib.Exporter().ExportAsync(request ?? new ExportRequest { Categories = All }, path, overwrite: false, null, Ct);
        return path;
    }

    /// <summary>
    /// RA-03: an export made for <paramref name="recipient"/> (ExportRequest.Recipient): its values become an agreement with that device
    /// only, so a reply from it may take values without a conflict. A plain <see cref="ExportAsync"/> may reach any device, and a reply
    /// to it asks.
    /// </summary>
    public static Task<string> ExportForAsync(TestLibrary lib, TestLibrary recipient) =>
        ExportAsync(lib, new ExportRequest { Categories = All, Recipient = recipient.Identity().DeviceId });

    /// <summary>RA-03: what the review page does: every listed change of the current analysis has been shown.</summary>
    public static async Task ShowAllChangesAsync(TestLibrary lib, Guid importId)
    {
        var review = await lib.Importer().GetReviewAsync(importId, Ct);
        long after = 0;
        while (true)
        {
            var page = await lib.Importer().GetChangesAsync(importId, null, after, 200, Ct);
            await lib.Importer().MarkChangesShownAsync(importId, review.Revision, page.Select(c => c.Seq).ToList(), Ct);
            if (page.Count < 200)
            {
                return;
            }

            after = page[^1].Seq;
        }
    }

    /// <summary>Open, resolve every conflict with <paramref name="resolution"/> (when given) and apply.</summary>
    public static async Task<(ImportReview Review, ImportCounters Applied)> ImportAsync(TestLibrary lib, string package, ConflictResolution? resolution = null, ImportOptions? options = null)
    {
        var review = await lib.Importer().OpenAsync(package, null, Ct);
        if (options is not null)
        {
            review = await lib.Importer().UpdateOptionsAsync(review.Import.Id, options, null, Ct);
        }

        if (resolution is { } r)
        {
            await lib.Importer().ResolveAsync(review.Import.Id, r, null, null, false, Ct);
        }

        var applied = await lib.Importer().ApplyAsync(review.Import.Id, null, Ct);
        return (review, applied);
    }

    /// <summary>
    /// SR-04: what the LAN inbox does for a package that an authenticated session received from <paramref name="sender"/>: open it as
    /// received from that paired device (only such a package may use the agreements with it), resolve and apply.
    /// </summary>
    public static async Task<(ImportReview Review, ImportCounters Applied)> ImportReceivedAsync(TestLibrary lib, string package, TestLibrary sender, ConflictResolution? resolution = null)
    {
        var review = await lib.Importer().OpenReceivedAsync(package, sender.Identity().DeviceId, null, Ct);
        if (resolution is { } r)
        {
            await lib.Importer().ResolveAsync(review.Import.Id, r, null, null, false, Ct);
        }

        var applied = await lib.Importer().ApplyAsync(review.Import.Id, null, Ct);
        return (review, applied);
    }

    /// <summary>SR-04: opens a package as received over an authenticated LAN session from <paramref name="sender"/> (not applied).</summary>
    public static Task<ImportReview> OpenReceivedAsync(TestLibrary lib, string package, TestLibrary sender) =>
        lib.Importer().OpenReceivedAsync(package, sender.Identity().DeviceId, null, Ct);

    public static void Exec(SqliteConnection c, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    public static string Dump(TestLibrary lib, string sql)
    {
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read())
        {
            lines.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return string.Join("\n", lines);
    }

    /// <summary>The user metadata that a round trip must preserve (ids, names, descriptions, favorites, tags, colors, collections and
    /// their hierarchy, memberships, smart filters).</summary>
    public const string UserMetadata = """
        SELECT 'item', id, display_name, coalesce(description, ''), is_favorite, extension FROM LibraryItems WHERE trashed_utc IS NULL
        UNION ALL SELECT 'tag', id, name, coalesce(color, ''), NULL, NULL FROM Tags WHERE id IN (SELECT tag_id FROM ItemTags)
        UNION ALL SELECT 'it', item_id, tag_id, NULL, NULL, NULL FROM ItemTags
        UNION ALL SELECT 'col', id, coalesce(parent_id, ''), name, coalesce(description, ''), is_smart || ':' || coalesce(smart_query_json, '') FROM Collections
        UNION ALL SELECT 'ci', collection_id, item_id, NULL, NULL, NULL FROM CollectionItems
        ORDER BY 1, 2, 3
        """;

    /// <summary>Every catalog table a refused import must leave untouched.</summary>
    public const string Everything = """
        SELECT 'item', id, display_name, coalesce(description, ''), is_favorite, coalesce(trashed_utc, 0) FROM LibraryItems
        UNION ALL SELECT 'tag', id, name, coalesce(color, ''), NULL, NULL FROM Tags
        UNION ALL SELECT 'it', item_id, tag_id, NULL, NULL, NULL FROM ItemTags
        UNION ALL SELECT 'col', id, coalesce(parent_id, ''), name, coalesce(description, ''), is_smart FROM Collections
        UNION ALL SELECT 'ci', collection_id, item_id, NULL, NULL, NULL FROM CollectionItems
        UNION ALL SELECT 'loc', id, item_id, path, NULL, NULL FROM FileLocations
        UNION ALL SELECT 'state', item_id, coalesce(name_hash, ''), coalesce(tags, ''), origin, origin_seq FROM SyncItemState
        UNION ALL SELECT 'obj', record_key, hash, origin, origin_seq, NULL FROM SyncObjectState
        UNION ALL SELECT 'map', kind, foreign_id, local_id, NULL, NULL FROM SyncIdMap
        ORDER BY 1, 2, 3
        """;

    public static async Task<IReadOnlyList<SyncConflict>> AllConflictsAsync(TestLibrary lib, Guid importId)
    {
        var all = new List<SyncConflict>();
        long after = 0;
        while (true)
        {
            var page = await lib.Importer().GetConflictsAsync(importId, null, after, 200, Ct);
            all.AddRange(page);
            if (page.Count < 200)
            {
                return all;
            }

            after = page[^1].Seq;
        }
    }
}
