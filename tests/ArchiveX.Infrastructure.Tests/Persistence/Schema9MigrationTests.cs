using ArchiveX.Application.Automation;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 14 schema 9 (migration 0009): libraries from every earlier schema upgrade additively — items, tags, collections, memberships
/// and sources (with their Phase 15 storage identity) are unchanged, the automation tables start empty, watching is off — and a
/// schema-9 library is refused untouched by a schema-8 build.
/// </summary>
public class Schema9MigrationTests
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
    public async Task Every_earlier_schema_upgrades_and_keeps_its_catalog(int schema)
    {
        using var dir = new TestDirectory();
        var facts = CreateOldLibrary(dir, schema);

        using var lib = await TestLibrary.CreateAsync(dir);

        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion);
        using var c = lib.Connections.Open();
        Assert.Equal(facts, Dump(c, Facts));
        Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        foreach (var table in new[] { "AutomationRules", "AutomationRuns", "AutomationChanges", "AutomationConflicts", "AutomationSchedules" })
        {
            Assert.Equal(0L, Scalar(c, $"SELECT count(*) FROM {table}"));
        }

        var store = lib.Get<IAutomationStore>();
        Assert.False(await store.IsWatchingEnabledAsync(Ct)); // watching is opt-in
        Assert.Empty(await store.ListRulesAsync(Ct));
        if (schema >= 8)
        {
            Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_FileLocations_SourceAvailability'")); // Phase 15 kept
        }
    }

    [Fact]
    public async Task A_schema_9_library_is_refused_by_a_schema_8_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();

        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);

        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(8).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }

    [Fact]
    public async Task Automation_values_are_constrained_by_the_schema()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO AutomationRules (id, name, sort_order, definition_json, created_utc, modified_utc) VALUES ('a', '', 1, '{}', 1, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO AutomationRules (id, name, sort_order, triggers, definition_json, created_utc, modified_utc) VALUES ('a', 'x', 1, 4, '{}', 1, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO AutomationRules (id, name, is_enabled, sort_order, definition_json, created_utc, modified_utc) VALUES ('a', 'x', 2, 1, '{}', 1, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO AutomationSchedules (id, kind, interval_min, created_utc, modified_utc) VALUES ('s', 0, 5, 1, 1)"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO AutomationSchedules (id, kind, created_utc, modified_utc) VALUES ('s', 4, 1, 1)"));
        Exec(c, "INSERT INTO AutomationRules (id, name, sort_order, definition_json, created_utc, modified_utc) VALUES ('a', 'x', 1, '{}', 1, 1)");
        Assert.Equal(0L, Scalar(c, "SELECT is_enabled FROM AutomationRules WHERE id = 'a'")); // disabled by default
        Exec(c, "INSERT INTO AutomationRuns (id, mode, trigger_kind, trigger_key, rules_json, created_utc) VALUES ('r1', 1, 1, 'import:x', '[]', 1)");
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO AutomationRuns (id, mode, trigger_kind, trigger_key, rules_json, created_utc) VALUES ('r2', 1, 1, 'import:x', '[]', 1)"));
    }
}
