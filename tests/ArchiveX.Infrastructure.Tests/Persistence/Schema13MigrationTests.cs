using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 20 schema 13 (migration 0013): the two journal tables are rebuilt to allow rename (4) and undo (5). A schema-12 library with
/// finished and unfinished journals upgrades with every operation and row intact (the rebuild must not cascade-delete rows), the child
/// table's foreign key points at the renamed parent, the new columns start empty, an undo must name what it reverses and only one live
/// undo per operation can exist, and a schema-13 library is refused untouched by a schema-12 build.
/// </summary>
public class Schema13MigrationTests
{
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

    private const string Journal = """
        SELECT 'op:' || id || ':' || kind || ':' || state || ':' || item_count || ':' || coalesce(destination, '') || ':' || coalesce(summary_json, '') FROM FileOperations
        UNION ALL SELECT 'row:' || operation_id || ':' || seq || ':' || action || ':' || step || ':' || outcome || ':' || coalesce(source_path, '') || ':' ||
            coalesce(destination_path, '') || ':' || coalesce(destination_file_id, '') || ':' || coalesce(content_hash, '') FROM FileOperationItems
        ORDER BY 1
        """;

    private static string Dump(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = Journal;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read())
        {
            lines.Add(r.GetString(0));
        }

        return string.Join("\n", lines);
    }

    [Fact]
    public async Task A_schema_12_journal_survives_the_rebuild_row_for_row()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(12, runner.Run(EmbeddedMigrations.All.Take(12).ToList()).ToVersion);
        string before;
        using (var c = factory.Open())
        {
            Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, destination, item_count, created_utc, summary_json) VALUES ('done', 2, 2, 0, 'C:\\B', 2, 1, '{}')");
            Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('open', 1, 1, 1, 1, 2)");
            Exec(c, "INSERT INTO FileOperationItems (operation_id, seq, display_name, action, source_path, destination_path, step, outcome, destination_file_id) VALUES ('done', 0, 'çiçek.jpg', 2, 'C:\\A\\çiçek.jpg', 'C:\\B\\çiçek.jpg', 4, 1, '0:1')");
            Exec(c, "INSERT INTO FileOperationItems (operation_id, seq, display_name, action, step, outcome) VALUES ('done', 1, 'b', 0, 4, 2)");
            Exec(c, "INSERT INTO FileOperationItems (operation_id, seq, display_name, action, step, content_hash) VALUES ('open', 0, 'ışık.mp4', 1, 1, $h)", ("$h", new string('a', 64)));
            before = Dump(c);
        }

        SqliteConnection.ClearAllPools();
        using var lib = await TestLibrary.CreateAsync(dir);
        Assert.True(lib.Database.SchemaVersion >= 13);
        using var db = lib.Connections.Open();
        Assert.Equal(before, Dump(db));
        Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
        Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal("FileOperations", Scalar(db, "SELECT \"table\" FROM pragma_foreign_key_list('FileOperationItems')"));
        Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name LIKE '%_v13'"));
        Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM FileOperations WHERE reverses_operation_id IS NOT NULL"));
        Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM FileOperationItems WHERE destination_source_id IS NOT NULL"));
        Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_FileOperationItems_Outcome'"));
        Assert.Equal(1L, Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name = 'UX_FileOperations_Reverses'"));
        Assert.NotEmpty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory, "*-before-v*.db"));

        Exec(db, "DELETE FROM FileOperations WHERE id = 'done'");
        Assert.Equal(0L, Scalar(db, "SELECT count(*) FROM FileOperationItems WHERE operation_id = 'done'")); // cascade still works
    }

    [Fact]
    public async Task Rename_and_undo_kinds_are_constrained()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('r', 4, 2, 0, 0, 1)");
        Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc, reverses_operation_id) VALUES ('u', 5, 0, 0, 0, 1, 'r')");
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('u2', 5, 0, 0, 0, 1)")); // an undo names its operation
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc, reverses_operation_id) VALUES ('m', 2, 0, 0, 0, 1, 'r')"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc) VALUES ('k', 6, 0, 0, 0, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc, reverses_operation_id) VALUES ('u3', 5, 1, 0, 0, 1, 'r')")); // one live undo
        Exec(c, "UPDATE FileOperations SET state = 3 WHERE id = 'u'");
        Exec(c, "INSERT INTO FileOperations (id, kind, state, conflict_policy, item_count, created_utc, reverses_operation_id) VALUES ('u4', 5, 0, 0, 0, 1, 'r')"); // after a discard
    }

    [Fact]
    public async Task A_schema_13_library_is_refused_by_a_schema_12_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(12).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }
}
