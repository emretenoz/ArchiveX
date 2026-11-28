using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Check #2 schema 15 (migration 0015, CHECK2-007): one new table (SyncImportChanges) and one new column with a default
/// (SyncImports.review_revision). A populated schema-14 library — items, tags, an import under review with a conflict, the export
/// ledger — upgrades with every existing row unchanged; the changes table starts empty and follows its import; a failure inside the
/// migration leaves the library at 14; a schema-15 library is refused untouched by a schema-14 build.
/// </summary>
public class Schema15MigrationTests
{
    private const string Import = "44444444-4444-4444-4444-444444444444";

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

    /// <summary>Every user table, row by row, without the new table; SyncImports without the new column.</summary>
    private static string Fingerprint(SqliteConnection c)
    {
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT IN ('SyncImportChanges', 'schema_migrations') AND name NOT LIKE 'ItemSearch%' ORDER BY name";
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
            cmd.CommandText = t == "SyncImports"
                ? "SELECT id, package_id, package_path, package_sha256, origin, origin_label, sequence, state, options_json, summary_json, cursor, conflicts, unresolved, error, created_utc, applied_utc, finished_utc FROM SyncImports"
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

    private static (AppPaths Paths, SqliteConnectionFactory Factory, MigrationRunner Runner) At14(TestDirectory dir)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(14, runner.Run(EmbeddedMigrations.All.Take(14).ToList()).ToVersion);
        using var c = factory.Open();
        Exec(c, $"""
            INSERT INTO LibraryItems (id, display_name, sort_name, size_bytes, storage_presence, availability, added_utc, modified_utc, description, is_favorite)
            VALUES ('11111111-1111-1111-1111-111111111111', 'çiçek.jpg', 'çiçek.jpg', 10, 2, 1, 1, 1, 'açıklama', 1);
            INSERT INTO Tags (id, name, name_key) VALUES ('22222222-2222-2222-2222-222222222222', 'İş', 'iş');
            INSERT INTO ItemTags (item_id, tag_id) VALUES ('11111111-1111-1111-1111-111111111111', '22222222-2222-2222-2222-222222222222');
            INSERT INTO SyncExportLedger (item_id, name_hash, desc_hash, favorite, package_id, exported_utc)
            VALUES ('11111111-1111-1111-1111-111111111111', 'h1', 'h2', 1, 'p', 3);
            INSERT INTO SyncImports (id, package_id, package_path, package_sha256, origin, origin_label, sequence, state, options_json, summary_json, conflicts, unresolved, created_utc)
            VALUES ('{Import}', 'pkg', 'C:\x\y.axmeta', '{new string('a', 64)}', '33333333-3333-3333-3333-333333333333', 'Dizüstü', 4, 0, NULL, NULL, 1, 1, 5);
            INSERT INTO SyncImportConflicts (import_id, seq, record_key, field, kind, label, local_text, incoming_text, local_hash)
            VALUES ('{Import}', 1, 'i:11111111-1111-1111-1111-111111111111', 1, 0, 'çiçek.jpg', 'açıklama', 'başka', 'h2');
            """);
        return (paths, factory, runner);
    }

    [Fact]
    public void A_populated_schema_14_library_upgrades_with_every_existing_row_unchanged()
    {
        using var dir = new TestDirectory();
        var (_, factory, runner) = At14(dir);
        string before;
        using (var c = factory.Open())
        {
            before = Fingerprint(c);
        }

        Assert.Equal(15, runner.Run(EmbeddedMigrations.All.Take(15).ToList()).ToVersion);
        using var db = factory.Open();
        Assert.Equal(before, Fingerprint(db));
        Assert.Equal(0L, (long)Scalar(db, "SELECT count(*) FROM SyncImportChanges")!);
        Assert.Equal(0L, (long)Scalar(db, $"SELECT review_revision FROM SyncImports WHERE id = '{Import}'")!);
        Assert.Equal("ok", (string)Scalar(db, "PRAGMA integrity_check")!);
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "PRAGMA foreign_key_check";
            using var r = cmd.ExecuteReader();
            Assert.False(r.Read());
        }

        // The reviewed changes follow their import; the CHECK constraints refuse unknown fields and kinds.
        Exec(db, $"""
            INSERT INTO SyncImportChanges (import_id, seq, record_key, field, kind, label, local_text, incoming_text, local_hash, incoming_hash)
            VALUES ('{Import}', 1, 'i:11111111-1111-1111-1111-111111111111', 0, 0, 'çiçek.jpg', 'çiçek.jpg', 'gül.jpg', 'a', 'b');
            """);
        Assert.Throws<SqliteException>(() => Exec(db, $"""
            INSERT INTO SyncImportChanges (import_id, seq, record_key, field, kind, local_hash, incoming_hash) VALUES ('{Import}', 2, 'x', 10, 0, 'a', 'b');
            """));
        Assert.Throws<SqliteException>(() => Exec(db, $"""
            INSERT INTO SyncImportChanges (import_id, seq, record_key, field, kind, local_hash, incoming_hash) VALUES ('{Import}', 3, 'i:11111111-1111-1111-1111-111111111111', 0, 1, 'a', 'b');
            """)); // the same record and field twice in one import
        Exec(db, $"DELETE FROM SyncImports WHERE id = '{Import}'");
        Assert.Equal(0L, (long)Scalar(db, "SELECT count(*) FROM SyncImportChanges")!);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void A_failure_inside_migration_15_leaves_the_library_at_14()
    {
        using var dir = new TestDirectory();
        var (_, factory, runner) = At14(dir);
        var broken = EmbeddedMigrations.All.Take(14)
            .Append(new Migration(15, EmbeddedMigrations.All[14].Name, EmbeddedMigrations.All[14].Sql + "\nSELECT * FROM no_such_table;"))
            .ToList();
        Assert.Throws<DatabaseSchemaException>(() => runner.Run(broken));
        using var c = factory.Open();
        Assert.Equal("14:0:0", (string)Scalar(c, """
            SELECT (SELECT max(version) FROM schema_migrations) || ':' || (SELECT count(*) FROM sqlite_master WHERE name = 'SyncImportChanges')
                || ':' || (SELECT count(*) FROM pragma_table_info('SyncImports') WHERE name = 'review_revision')
            """)!);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task A_schema_15_library_is_refused_by_a_schema_14_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        var version = lib.Database.SchemaVersion;
        Assert.True(version >= 15);
        lib.CloseKeepingFiles();
        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        var error = Assert.Throws<DatabaseSchemaException>(() => runner.Run(EmbeddedMigrations.All.Take(14).ToList()));
        Assert.Contains("schema version " + version, error.Message, StringComparison.Ordinal);
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }
}
