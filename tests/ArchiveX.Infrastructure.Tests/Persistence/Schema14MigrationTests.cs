using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Check #2 schema 14 (migration 0014, CHECK2-007): two new tables, nothing else. A populated schema-13 library (items, tags, sync bases,
/// file-operation journal) upgrades with every existing table unchanged; the ledger starts empty and follows item deletion; a failure
/// inside the migration leaves the library at 13; a schema-14 library is refused untouched by a schema-13 build.
/// </summary>
public class Schema14MigrationTests
{
    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string Fingerprint(SqliteConnection c)
    {
        // Every user table except the two new ones, row by row (content of each row as text, in rowid / primary-key order).
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('SyncExportLedger', 'SyncExportStaging', 'schema_migrations') AND name NOT LIKE 'ItemSearch%' ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                tables.Add(r.GetString(0));
            }
        }

        var lines = new List<string>();
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{t}\"";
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

    private static (AppPaths Paths, SqliteConnectionFactory Factory, MigrationRunner Runner) At13(TestDirectory dir)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(13, runner.Run(EmbeddedMigrations.All.Take(13).ToList()).ToVersion);
        using var c = factory.Open();
        Exec(c, """
            INSERT INTO LibraryItems (id, display_name, sort_name, size_bytes, storage_presence, availability, added_utc, modified_utc, description, is_favorite)
            VALUES ('11111111-1111-1111-1111-111111111111', 'çiçek.jpg', 'çiçek.jpg', 10, 2, 1, 1, 1, 'açıklama', 1);
            INSERT INTO Tags (id, name, name_key) VALUES ('22222222-2222-2222-2222-222222222222', 'İş', 'iş');
            INSERT INTO ItemTags (item_id, tag_id) VALUES ('11111111-1111-1111-1111-111111111111', '22222222-2222-2222-2222-222222222222');
            INSERT INTO SyncItemState (item_id, name_hash, desc_hash, favorite, origin, origin_seq, synced_utc)
            VALUES ('11111111-1111-1111-1111-111111111111', 'h1', 'h2', 1, '33333333-3333-3333-3333-333333333333', 4, 5);
            INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('op', 1, 2, 0, 1, 1);
            INSERT INTO FileOperationItems (operation_id, seq, display_name, action, step, outcome) VALUES ('op', 0, 'ağaç.png', 1, 4, 1);
            """);
        return (paths, factory, runner);
    }

    [Fact]
    public void A_populated_schema_13_library_upgrades_with_every_existing_row_unchanged()
    {
        using var dir = new TestDirectory();
        var (_, factory, runner) = At13(dir);
        string before;
        using (var c = factory.Open())
        {
            before = Fingerprint(c);
        }

        Assert.Equal(14, runner.Run(EmbeddedMigrations.All.Take(14).ToList()).ToVersion); // pinned: schema 15 has its own tests
        using var db = factory.Open();
        Assert.Equal(before, Fingerprint(db));
        using var check = db.CreateCommand();
        check.CommandText = "SELECT (SELECT count(*) FROM SyncExportLedger) + (SELECT count(*) FROM SyncExportStaging)";
        Assert.Equal(0L, (long)check.ExecuteScalar()!);
        check.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", (string)check.ExecuteScalar()!);
        check.CommandText = "PRAGMA foreign_key_check";
        using (var r = check.ExecuteReader())
        {
            Assert.False(r.Read());
        }

        // The ledger follows item deletion (no dangling rows).
        Exec(db, """
            INSERT INTO SyncExportLedger (item_id, name_hash, package_id, exported_utc) VALUES ('11111111-1111-1111-1111-111111111111', 'x', 'p', 1);
            DELETE FROM LibraryItems WHERE id = '11111111-1111-1111-1111-111111111111';
            """);
        check.CommandText = "SELECT count(*) FROM SyncExportLedger";
        Assert.Equal(0L, (long)check.ExecuteScalar()!);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void A_failure_inside_migration_14_leaves_the_library_at_13()
    {
        using var dir = new TestDirectory();
        var (_, factory, runner) = At13(dir);
        var broken = EmbeddedMigrations.All.Take(13)
            .Append(new Migration(14, EmbeddedMigrations.All[13].Name, EmbeddedMigrations.All[13].Sql + "\nSELECT * FROM no_such_table;"))
            .ToList();
        Assert.Throws<DatabaseSchemaException>(() => runner.Run(broken));
        using var c = factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT max(version) FROM schema_migrations) || ':' || (SELECT count(*) FROM sqlite_master WHERE name = 'SyncExportLedger')";
        Assert.Equal("13:0", (string)cmd.ExecuteScalar()!);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void A_schema_14_library_is_refused_by_a_schema_13_build_without_changes()
    {
        using var dir = new TestDirectory();
        var (paths, _, runner) = At13(dir);
        Assert.Equal(14, runner.Run(EmbeddedMigrations.All.Take(14).ToList()).ToVersion);
        SqliteConnection.ClearAllPools();
        var before = File.ReadAllBytes(paths.DatabaseFile);
        var older = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        var error = Assert.Throws<DatabaseSchemaException>(() => older.Run(EmbeddedMigrations.All.Take(13).ToList()));
        Assert.Contains("schema version 14", error.Message, StringComparison.Ordinal);
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }
}
