using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Check #2 final re-audit, schema 16 (migration 0016, RA-03): three new tables (per-peer bases of items and definitions, per-peer
/// export ledger), two triggers and one new column with a default (SyncImportChanges.shown). A populated schema-15 library upgrades with
/// every existing row unchanged; the per-peer bases start as a copy of the existing bases under the device that set them; the old
/// export ledger is not bound to anyone; a failure inside the migration leaves the library at 15; a schema-16 library is refused
/// untouched by a schema-15 build.
/// </summary>
public class Schema16MigrationTests
{
    private const string Import = "44444444-4444-4444-4444-444444444444";
    private const string Item = "11111111-1111-1111-1111-111111111111";
    private const string Tag = "22222222-2222-2222-2222-222222222222";
    private const string Peer = "33333333-3333-3333-3333-333333333333";

    private static readonly string[] NewTables = ["SyncPeerItemState", "SyncPeerObjectState", "SyncPeerExportLedger", "schema_migrations"];

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    /// <summary>Every user table, row by row, without the new tables; SyncImportChanges without the new column.</summary>
    private static string Fingerprint(SqliteConnection c)
    {
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'ItemSearch%' ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!NewTables.Contains(r.GetString(0)))
                {
                    tables.Add(r.GetString(0));
                }
            }
        }

        var lines = new List<string>();
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = t == "SyncImportChanges"
                ? "SELECT import_id, seq, record_key, field, kind, label, local_text, incoming_text, local_hash, incoming_hash FROM SyncImportChanges"
                : $"SELECT * FROM \"{t}\"";
            using var r = cmd.ExecuteReader();
            var rows = new List<string>();
            while (r.Read())
            {
                rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture))));
            }

            rows.Sort(StringComparer.Ordinal);
            lines.Add(t + ":" + string.Join(";", rows));
        }

        return string.Join("\n", lines);
    }

    private static (SqliteConnectionFactory Factory, MigrationRunner Runner) At15(TestDirectory dir)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(15, runner.Run(EmbeddedMigrations.All.Take(15).ToList()).ToVersion);
        using var c = factory.Open();
        Exec(c, $"""
            INSERT INTO LibraryItems (id, display_name, sort_name, size_bytes, storage_presence, availability, added_utc, modified_utc, description, is_favorite)
            VALUES ('{Item}', 'çiçek.jpg', 'çiçek.jpg', 10, 2, 1, 1, 1, 'açıklama', 1);
            INSERT INTO Tags (id, name, name_key) VALUES ('{Tag}', 'İş', 'iş');
            INSERT INTO SyncItemState (item_id, name_hash, desc_hash, favorite, tags, collections, origin, origin_seq, seen, synced_utc)
            VALUES ('{Item}', 'h1', 'h2', 1, '{Tag}', NULL, '{Peer}', 7, '{Peer}:7', 9);
            INSERT INTO SyncObjectState (record_key, hash, origin, origin_seq, synced_utc) VALUES ('t:{Tag}', 'th', '{Peer}', 7, 9);
            INSERT INTO SyncExportLedger (item_id, name_hash, desc_hash, favorite, package_id, exported_utc) VALUES ('{Item}', 'h1', 'h2', 1, 'p', 3);
            INSERT INTO SyncImports (id, package_id, package_path, package_sha256, origin, origin_label, sequence, state, conflicts, unresolved, created_utc)
            VALUES ('{Import}', 'pkg', 'C:\x\y.axmeta', '{new string('a', 64)}', '{Peer}', 'Dizüstü', 8, 0, 0, 0, 5);
            INSERT INTO SyncImportChanges (import_id, seq, record_key, field, kind, label, local_text, incoming_text, local_hash, incoming_hash)
            VALUES ('{Import}', 1, 'i:{Item}', 1, 0, 'çiçek.jpg', 'açıklama', 'başka', 'a', 'b');
            """);
        return (factory, runner);
    }

    [Fact]
    public void A_populated_schema_15_library_upgrades_with_every_row_unchanged_and_bases_copied_per_peer()
    {
        using var dir = new TestDirectory();
        var (factory, runner) = At15(dir);
        string before;
        using (var c = factory.Open())
        {
            before = Fingerprint(c);
        }

        Assert.Equal(16, runner.Run(EmbeddedMigrations.All.Take(16).ToList()).ToVersion);
        using var db = factory.Open();
        Assert.Equal(before, Fingerprint(db));
        Assert.Equal($"{Item}|{Peer}|h1|h2|1|{Tag}|∅|7|{Peer}:7|9", Row(db, "SELECT item_id, peer, name_hash, desc_hash, favorite, tags, coalesce(details_hash, '∅'), origin_seq, seen, synced_utc FROM SyncPeerItemState"));
        Assert.Equal($"t:{Tag}|{Peer}|th|7", Row(db, "SELECT record_key, peer, hash, origin_seq FROM SyncPeerObjectState"));
        Assert.Equal(0L, (long)Scalar(db, "SELECT count(*) FROM SyncPeerExportLedger")!); // nobody knows whom old exports reached
        Assert.Equal(0L, (long)Scalar(db, "SELECT shown FROM SyncImportChanges")!);
        Assert.Equal("ok", (string)Scalar(db, "PRAGMA integrity_check")!);
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "PRAGMA foreign_key_check";
            using var r = cmd.ExecuteReader();
            Assert.False(r.Read());
        }

        // The per-peer rows follow their item and definition; the CHECK constraint refuses a bad shown value.
        Exec(db, $"INSERT INTO SyncPeerExportLedger (item_id, peer, name_hash, package_id, bound_utc) VALUES ('{Item}', '{Peer}', 'h1', 'p', 1)");
        Assert.Throws<SqliteException>(() => Exec(db, "UPDATE SyncImportChanges SET shown = 2"));
        Exec(db, $"DELETE FROM Tags WHERE id = '{Tag}'");
        Assert.Equal(0L, (long)Scalar(db, "SELECT count(*) FROM SyncPeerObjectState")!);
        Exec(db, $"DELETE FROM LibraryItems WHERE id = '{Item}'");
        Assert.Equal("0|0", (string)Scalar(db, "SELECT (SELECT count(*) FROM SyncPeerItemState) || '|' || (SELECT count(*) FROM SyncPeerExportLedger)")!);
        SqliteConnection.ClearAllPools();
    }

    private static string Row(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        var row = string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "∅" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(r.Read());
        return row;
    }

    [Fact]
    public void A_failure_inside_migration_16_leaves_the_library_at_15()
    {
        using var dir = new TestDirectory();
        var (factory, runner) = At15(dir);
        var broken = EmbeddedMigrations.All.Take(15)
            .Append(new Migration(16, EmbeddedMigrations.All[15].Name, EmbeddedMigrations.All[15].Sql + "\nSELECT * FROM no_such_table;"))
            .ToList();
        Assert.Throws<DatabaseSchemaException>(() => runner.Run(broken));
        using var c = factory.Open();
        Assert.Equal("15:0:0", (string)Scalar(c, """
            SELECT (SELECT max(version) FROM schema_migrations) || ':' || (SELECT count(*) FROM sqlite_master WHERE name IN ('SyncPeerItemState', 'SyncPeerObjectState', 'SyncPeerExportLedger', 'TR_Sync_TagDeletedPeerBases'))
                || ':' || (SELECT count(*) FROM pragma_table_info('SyncImportChanges') WHERE name = 'shown')
            """)!);
        SqliteConnection.ClearAllPools();
    }

    // Check #2 safety re-audit (round 4, RA-04 §5.4): a schema-15 library with one orphan row in SyncItemState (written with foreign
    // keys off, e.g. by an external tool) stayed at 15: migration 16 copies SyncItemState into SyncPeerItemState, and the copy of the
    // orphan failed the foreign-key check before the runner could compare anything. A pre-existing orphan must not block the upgrade.
    private const string Orphan = "99999999-9999-9999-9999-999999999999";

    private static void InsertOrphanBase(SqliteConnectionFactory factory)
    {
        using var c = factory.Open();
        Exec(c, $"""
            PRAGMA foreign_keys = OFF;
            INSERT INTO SyncItemState (item_id, name_hash, desc_hash, favorite, tags, collections, origin, origin_seq, seen, synced_utc)
            VALUES ('{Orphan}', 'o1', NULL, NULL, NULL, NULL, '{Peer}', 3, '{Peer}:3', 4);
            PRAGMA foreign_keys = ON;
            """);
    }

    [Fact]
    public void A_schema_15_library_with_an_orphan_sync_base_still_upgrades_to_16()
    {
        using var dir = new TestDirectory();
        var (factory, runner) = At15(dir);
        InsertOrphanBase(factory);

        Assert.Equal(16, runner.Run(EmbeddedMigrations.All.Take(16).ToList()).ToVersion);

        using var db = factory.Open();
        Assert.Equal(16L, (long)Scalar(db, "PRAGMA user_version")!);
        Assert.Equal(1L, (long)Scalar(db, "SELECT count(*) FROM LibraryItems")!);
        Assert.Equal($"{Item}|{Peer}|h1", Row(db, $"SELECT item_id, peer, name_hash FROM SyncPeerItemState WHERE item_id = '{Item}'"));
        // The orphan is left as it was (and its copy as well) for the repair tools; nothing was deleted.
        Assert.Equal(1L, (long)Scalar(db, $"SELECT count(*) FROM SyncItemState WHERE item_id = '{Orphan}'")!);
        Assert.Equal("ok", (string)Scalar(db, "PRAGMA integrity_check")!);
        SqliteConnection.ClearAllPools();
    }

    // RA-04, the other side: with the orphan present, a migration 16 that adds a new dangling reference is still rolled back.
    [Fact]
    public void A_migration_16_that_adds_a_dangling_reference_is_rolled_back_even_with_an_orphan_present()
    {
        using var dir = new TestDirectory();
        var (factory, runner) = At15(dir);
        InsertOrphanBase(factory);
        var broken = EmbeddedMigrations.All.Take(15)
            .Append(new Migration(16, EmbeddedMigrations.All[15].Name, EmbeddedMigrations.All[15].Sql + $"\nDELETE FROM LibraryItems WHERE id = '{Item}';"))
            .ToList();

        Assert.Throws<DatabaseSchemaException>(() => runner.Run(broken));

        using var c = factory.Open();
        Assert.Equal("15:1:0", (string)Scalar(c, """
            SELECT (SELECT max(version) FROM schema_migrations) || ':' || (SELECT count(*) FROM LibraryItems)
                || ':' || (SELECT count(*) FROM sqlite_master WHERE name = 'SyncPeerItemState')
            """)!);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_schema_16_library_is_refused_by_a_schema_15_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        var version = lib.Database.SchemaVersion;
        Assert.True(version >= 16);
        lib.CloseKeepingFiles();
        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        var error = Assert.Throws<DatabaseSchemaException>(() => runner.Run(EmbeddedMigrations.All.Take(15).ToList()));
        Assert.Contains("schema version " + version, error.Message, StringComparison.Ordinal);
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }
}
