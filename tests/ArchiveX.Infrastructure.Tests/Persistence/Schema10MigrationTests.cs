using ArchiveX.Application.Sync;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 16 schema 10 (migration 0010): libraries from every earlier schema upgrade additively — items, tags, collections, memberships
/// and sources are unchanged, every sync table starts empty (no tombstone is invented for existing rows), and a
/// schema-10 library is refused untouched by a schema-9 build. Deletion tombstones are written by triggers for every deletion path.
/// </summary>
public class Schema10MigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] p)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in p)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static string Dump(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read())
        {
            lines.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
        }

        return string.Join("\n", lines);
    }

    private const string Facts = """
        SELECT 'item', id, display_name, is_favorite, availability FROM LibraryItems
        UNION ALL SELECT 'tag', id, name, color, NULL FROM Tags
        UNION ALL SELECT 'it', item_id, tag_id, NULL, NULL FROM ItemTags
        UNION ALL SELECT 'col', id, name, is_smart, NULL FROM Collections
        UNION ALL SELECT 'ci', collection_id, item_id, added_utc, NULL FROM CollectionItems
        UNION ALL SELECT 'src', id, root_path, display_name, availability FROM Sources
        ORDER BY 1, 2, 3
        """;

    private static string CreateOldLibrary(TestDirectory dir, int schema)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(schema, runner.Run(EmbeddedMigrations.All.Take(schema).ToList()).ToVersion);
        var source = Guid.CreateVersion7().ToString("D");
        var item = Guid.CreateVersion7().ToString("D");
        var tag = Guid.CreateVersion7().ToString("D");
        var collection = Guid.CreateVersion7().ToString("D");
        var root = dir.Combine("Arşiv");
        var file = Path.Combine(root, "özet.pdf");
        string facts;
        using (var c = factory.Open())
        {
            Exec(c, "INSERT INTO Sources (id, root_path, root_key, display_name, is_enabled, availability, added_utc) VALUES ($id, $r, $k, 'Arşiv', 1, 1, 1)",
                ("$id", source), ("$r", root), ("$k", PathKey.From(root)));
            Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, extension, is_favorite, size_bytes, storage_presence, availability, added_utc, modified_utc) VALUES ($id, 'özet.pdf', 'OZET.PDF', 'pdf', 1, 10, 2, 1, 1, 1)",
                ("$id", item));
            Exec(c, "INSERT INTO FileLocations (id, item_id, kind, source_id, path, path_key, availability, size_bytes, added_utc) VALUES ($id, $item, 2, $s, $p, $k, 1, 10, 1)",
                ("$id", Guid.CreateVersion7().ToString("D")), ("$item", item), ("$s", source), ("$p", file), ("$k", PathKey.From(file)));
            Exec(c, "INSERT INTO Tags (id, name, name_key, color) VALUES ($id, 'İş', 'İŞ', '#112233')", ("$id", tag));
            Exec(c, "INSERT INTO ItemTags (item_id, tag_id) VALUES ($i, $t)", ("$i", item), ("$t", tag));
            Exec(c, "INSERT INTO Collections (id, name, created_utc, modified_utc) VALUES ($id, 'Proje', 1, 1)", ("$id", collection));
            Exec(c, "INSERT INTO CollectionItems (collection_id, item_id, added_utc) VALUES ($c, $i, 42)", ("$c", collection), ("$i", item));
            facts = Dump(c, Facts);
        }

        SqliteConnection.ClearAllPools();
        return facts;
    }


    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task Every_earlier_schema_upgrades_and_keeps_its_catalog(int schema)
    {
        using var dir = new TestDirectory();
        var facts = CreateOldLibrary(dir, schema);

        using var lib = await TestLibrary.CreateAsync(dir);

        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion); // 10, plus later migrations (Phase 17: 11)
        using var c = lib.Connections.Open();
        Assert.Equal(facts, Dump(c, Facts));
        Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        foreach (var table in new[] { "SyncItemState", "SyncObjectState", "SyncTombstones", "SyncPeers", "SyncIdMap", "SyncSourceMap", "SyncForeignLocations", "SyncImports", "SyncImportConflicts", "SyncTransfers", "SyncTransferFiles" })
        {
            Assert.Equal(0L, Scalar(c, $"SELECT count(*) FROM {table}"));
        }

        Assert.Equal(0L, await lib.Get<ISyncCatalog>().CountPlaceholdersAsync(Ct));
        if (schema >= 9)
        {
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_AutomationRules_Order'")); // Phase 14 kept
        }
    }

    [Fact]
    public async Task A_schema_10_library_is_refused_by_a_schema_9_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();

        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);

        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(9).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }

    [Fact]
    public async Task Deletions_leave_tombstones_and_a_recreated_record_clears_its_tombstone()
    {
        using var lib = await TestLibrary.CreateAsync();
        var tag = await lib.Tags.CreateAsync("Silinecek", "#ABCDEF", Ct);
        var collection = await lib.Collections.CreateAsync("Geçici", null, "not", Ct);
        await lib.Tags.DeleteAsync(tag.Id, Ct);
        await lib.Collections.DeleteAsync(collection.Id, Ct);
        using var c = lib.Connections.Open();
        Assert.Equal("{\"name\":\"Silinecek\",\"color\":\"#ABCDEF\"}", Scalar(c, $"SELECT value_json FROM SyncTombstones WHERE record_key = 't:{tag.Id:D}'"));
        Assert.Equal(1L, Scalar(c, $"SELECT count(*) FROM SyncTombstones WHERE record_key = 'c:{collection.Id:D}'"));
        Exec(c, "INSERT INTO Tags (id, name, name_key, color) VALUES ($id, 'Silinecek', 'SILINECEK', NULL)", ("$id", tag.Id.ToString("D")));
        Assert.Equal(0L, Scalar(c, $"SELECT count(*) FROM SyncTombstones WHERE record_key = 't:{tag.Id:D}'"));
    }

    [Fact]
    public async Task Sync_values_are_constrained_by_the_schema()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO SyncImports (id, package_id, package_path, package_sha256, origin, origin_label, sequence, state, created_utc) VALUES ('i', 'p', 'x', 'short', 'o', 'l', 1, 0, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO SyncTransfers (id, direction, peer_device, peer_label, state, plan_sha256, file_count, total_bytes, protocol, created_utc) VALUES ('t', 2, 'p', 'l', 0, $h, 1, 1, 1, 1)", ("$h", new string('a', 64))));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO SyncPeers (device_id, label, first_seen_utc) VALUES ('d', '', 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO SyncForeignLocations (item_id, origin, source_id, relative_path, size_bytes) VALUES ('missing', 'o', 's', 'a', 1)")); // item must exist
    }
}
