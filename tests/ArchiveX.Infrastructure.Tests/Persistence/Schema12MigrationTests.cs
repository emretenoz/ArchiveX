using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 19 schema 12 (migration 0012): libraries from every earlier schema upgrade additively; catalog facts and the Phase 14, 16 and
/// 17 tables are unchanged, the two file-operation tables start empty; a schema-12 library is refused untouched by a schema-11 build;
/// journal rows cannot exist without their operation, the CHECK constraints refuse unknown kinds, steps and outcomes, and the journal
/// deliberately has no foreign key to items (deleting an item never deletes the record of what was done to its file).
/// </summary>
public class Schema12MigrationTests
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

    private const string Facts = """
        SELECT 'item:' || id || ':' || display_name || ':' || is_favorite FROM LibraryItems
        UNION ALL SELECT 'tag:' || id || ':' || name FROM Tags
        UNION ALL SELECT 'it:' || item_id || ':' || tag_id FROM ItemTags
        UNION ALL SELECT 'col:' || id || ':' || name FROM Collections
        ORDER BY 1
        """;

    private static string Dump(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = Facts;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read())
        {
            lines.Add(r.GetString(0));
        }

        return string.Join("\n", lines);
    }

    private static string CreateOldLibrary(TestDirectory dir, int schema)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(schema, runner.Run(EmbeddedMigrations.All.Take(schema).ToList()).ToVersion);
        var item = Guid.CreateVersion7().ToString("D");
        var tag = Guid.CreateVersion7().ToString("D");
        string facts;
        using (var c = factory.Open())
        {
            Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, extension, is_favorite, size_bytes, storage_presence, availability, added_utc, modified_utc) VALUES ($id, 'çiçek.jpg', 'CICEK.JPG', 'jpg', 1, 10, 2, 1, 1, 1)",
                ("$id", item));
            Exec(c, "INSERT INTO Tags (id, name, name_key, color) VALUES ($id, 'Gezi', 'GEZI', NULL)", ("$id", tag));
            Exec(c, "INSERT INTO ItemTags (item_id, tag_id) VALUES ($i, $t)", ("$i", item), ("$t", tag));
            Exec(c, "INSERT INTO Collections (id, name, created_utc, modified_utc) VALUES ($id, 'Albüm', 1, 1)", ("$id", Guid.CreateVersion7().ToString("D")));
            facts = Dump(c);
        }

        SqliteConnection.ClearAllPools();
        return facts;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public async Task Every_earlier_schema_upgrades_and_keeps_its_catalog(int schema)
    {
        using var dir = new TestDirectory();
        var facts = CreateOldLibrary(dir, schema);
        using var lib = await TestLibrary.CreateAsync(dir);
        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion);
        Assert.True(lib.Database.SchemaVersion >= 12);
        using var c = lib.Connections.Open();
        Assert.Equal(facts, Dump(c));
        Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM FileOperations"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM FileOperationItems"));
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_AutomationRules_Order'")); // Phase 14 kept
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'SyncTombstones'")); // Phase 16 kept
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'PluginLabels'")); // Phase 17 kept
        Assert.NotEmpty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory, "*.db"));
    }

    [Fact]
    public async Task A_schema_12_library_is_refused_by_a_schema_11_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(11).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }

    [Fact]
    public async Task Journal_rows_need_their_operation_and_valid_values_and_survive_the_item()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.jpg");
        using var c = lib.Connections.Open();
        Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('op', 2, 1, 0, 1, 1)");
        Exec(c, "INSERT INTO FileOperationItems (operation_id, seq, item_id, display_name, action) VALUES ('op', 0, $i, 'a.jpg', 2)", ("$i", item.Id.ToString("D")));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperationItems (operation_id, seq, display_name, action) VALUES ('missing', 0, 'x', 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('k', 9, 0, 0, 0, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperationItems (operation_id, seq, display_name, action) VALUES ('op', 1, 'x', 7)"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE FileOperationItems SET step = 9 WHERE seq = 0"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE FileOperationItems SET outcome = 8 WHERE seq = 0"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE FileOperationItems SET content_hash = 'short' WHERE seq = 0"));
        Exec(c, "DELETE FROM FileLocations WHERE item_id = $i", ("$i", item.Id.ToString("D")));
        Exec(c, "DELETE FROM LibraryItems WHERE id = $i", ("$i", item.Id.ToString("D")));
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM FileOperationItems")); // the record of what was done stays
        Exec(c, "DELETE FROM FileOperations WHERE id = 'op'");
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM FileOperationItems")); // rows go with their operation
    }
}
