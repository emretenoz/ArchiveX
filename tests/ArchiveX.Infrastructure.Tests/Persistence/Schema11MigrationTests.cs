using ArchiveX.Application.Plugins;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Plugin;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 17 schema 11 (migration 0011): libraries from every earlier schema upgrade additively — the catalog facts, the Phase 14 rules,
/// the Phase 16 sync tables are unchanged, the two plugin-label tables start empty; a schema-11 library is refused untouched by a
/// schema-10 build; plugin labels cannot exist without their item and run, and disappear with the item.
/// </summary>
public class Schema11MigrationTests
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
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task Every_earlier_schema_upgrades_and_keeps_its_catalog(int schema)
    {
        using var dir = new TestDirectory();
        var facts = CreateOldLibrary(dir, schema);
        using var lib = await TestLibrary.CreateAsync(dir);
        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion);
        Assert.True(lib.Database.SchemaVersion >= 11);
        using var c = lib.Connections.Open();
        Assert.Equal(facts, Dump(c));
        Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM PluginLabelRuns"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM PluginLabels"));
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_AutomationRules_Order'")); // Phase 14 kept
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'SyncTombstones'")); // Phase 16 kept
        // A backup was taken before the migration (existing libraries only).
        Assert.NotEmpty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory, "*.db"));
    }

    [Fact]
    public async Task A_schema_11_library_is_refused_by_a_schema_10_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(10).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }

    [Fact]
    public async Task Plugin_labels_need_their_run_and_item_and_go_with_the_item()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.jpg");
        var catalog = lib.Get<IPluginCatalog>();
        var run = Guid.NewGuid();
        await catalog.StartLabelRunAsync("example.plugin", run, TestLibrary.Start, Ct);
        await catalog.AddLabelsAsync("example.plugin", run, [new ItemLabels(item.Id, ["x", "y"])], Ct);
        // Pending labels are not visible.
        Assert.Empty(await catalog.ReadItemLabelsAsync(item.Id, Ct));
        await catalog.CompleteLabelRunAsync("example.plugin", run, TestLibrary.Start, Ct);
        Assert.Equal(2, (await catalog.ReadItemLabelsAsync(item.Id, Ct)).Count);
        using var c = lib.Connections.Open();
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO PluginLabels (run_id, item_id, label) VALUES ($r, 'missing', 'x')", ("$r", run.ToString("D"))));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO PluginLabels (run_id, item_id, label) VALUES ('missing', $i, 'x')", ("$i", item.Id.ToString("D"))));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO PluginLabels (run_id, item_id, label) VALUES ($r, $i, '')", ("$r", run.ToString("D")), ("$i", item.Id.ToString("D"))));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO PluginLabelRuns (run_id, plugin_id, state, started_utc) VALUES ('r2', 'example.plugin', 1, 1)")); // one current run per plugin
        Exec(c, "DELETE FROM FileLocations WHERE item_id = $i", ("$i", item.Id.ToString("D"))); // locations are restricted, not cascaded
        Exec(c, "DELETE FROM LibraryItems WHERE id = $i", ("$i", item.Id.ToString("D")));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM PluginLabels"));
    }

    [Fact]
    public async Task A_second_complete_run_replaces_the_first_atomically()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("b.jpg");
        var catalog = lib.Get<IPluginCatalog>();
        var first = Guid.NewGuid();
        await catalog.StartLabelRunAsync("example.plugin", first, TestLibrary.Start, Ct);
        await catalog.AddLabelsAsync("example.plugin", first, [new ItemLabels(item.Id, ["old"])], Ct);
        await catalog.CompleteLabelRunAsync("example.plugin", first, TestLibrary.Start, Ct);
        var second = Guid.NewGuid();
        await catalog.StartLabelRunAsync("example.plugin", second, TestLibrary.Start, Ct);
        await catalog.AddLabelsAsync("example.plugin", second, [new ItemLabels(item.Id, ["new"])], Ct);
        Assert.Equal(["old"], (await catalog.ReadItemLabelsAsync(item.Id, Ct)).Select(l => l.Label));
        await catalog.CompleteLabelRunAsync("example.plugin", second, TestLibrary.Start, Ct);
        Assert.Equal(["new"], (await catalog.ReadItemLabelsAsync(item.Id, Ct)).Select(l => l.Label));
        // A completed run cannot receive more labels or be completed twice.
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AddLabelsAsync("example.plugin", second, [new ItemLabels(item.Id, ["late"])], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CompleteLabelRunAsync("example.plugin", second, TestLibrary.Start, Ct));
    }
}
