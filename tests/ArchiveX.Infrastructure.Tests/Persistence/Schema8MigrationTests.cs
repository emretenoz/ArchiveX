using ArchiveX.Application.Sources;
using ArchiveX.Domain.Library;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 15 schema 8 (migration 0008): libraries from every earlier schema upgrade additively; a referenced folder registered before
/// Phase 15 keeps its id, root, items and availability and starts with an unknown state and no recorded identity (adopted at its
/// first check); a schema-8 library is refused untouched by a schema-7 build.
/// </summary>
public class Schema8MigrationTests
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

    /// <summary>An old library with one source (as Phase 3-13 wrote it) holding one Offline referenced item.</summary>
    private static (Guid Source, Guid Item) CreateOldLibrary(TestDirectory dir, int schema, string root)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(schema, runner.Run(EmbeddedMigrations.All.Take(schema).ToList()).ToVersion);
        var source = Guid.CreateVersion7();
        var item = Guid.CreateVersion7();
        var file = Path.Combine(root, "tatil.jpg");
        using (var c = factory.Open())
        {
            Exec(c, "INSERT INTO Sources (id, root_path, root_key, display_name, is_enabled, availability, added_utc) VALUES ($id, $r, $k, 'Arşiv', 1, 3, 1)",
                ("$id", source.ToString("D")), ("$r", root), ("$k", PathKey.From(root)));
            Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, extension, size_bytes, storage_presence, availability, added_utc, modified_utc) VALUES ($id, 'tatil.jpg', 'TATIL.JPG', 'jpg', 10, 2, 3, 1, 1)",
                ("$id", item.ToString("D")));
            Exec(c, "INSERT INTO FileLocations (id, item_id, kind, source_id, path, path_key, availability, size_bytes, added_utc) VALUES ($id, $item, 2, $s, $p, $k, 3, 10, 1)",
                ("$id", Guid.CreateVersion7().ToString("D")), ("$item", item.ToString("D")), ("$s", source.ToString("D")), ("$p", file), ("$k", PathKey.From(file)));
        }

        SqliteConnection.ClearAllPools();
        return (source, item);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task Every_earlier_schema_upgrades_and_keeps_its_sources(int schema)
    {
        using var dir = new TestDirectory();
        var root = dir.Combine("Arşiv");
        var (sourceId, itemId) = CreateOldLibrary(dir, schema, root);

        using var lib = await TestLibrary.CreateAsync(dir);

        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion);
        var source = await lib.Get<ISourceService>().GetAsync(sourceId, Ct);
        Assert.NotNull(source);
        Assert.Equal(root, source.RootPath);
        Assert.Equal(SourceState.Unknown, source.State);
        Assert.True(source.Identity.IsEmpty);
        Assert.Null(source.RelocatingFrom);
        Assert.Equal(AvailabilityStatus.Offline, (await lib.Catalog.GetItemAsync(itemId, Ct))!.Availability); // nothing reinterpreted
        using var c = lib.Connections.Open();
        Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
        Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        Assert.Equal(1L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE name = 'IX_FileLocations_SourceAvailability'"));
    }

    [Fact]
    public async Task An_upgraded_source_adopts_its_identity_at_the_first_check()
    {
        using var dir = new TestDirectory();
        var root = dir.Combine("Arşiv");
        Directory.CreateDirectory(root);
        var (sourceId, _) = CreateOldLibrary(dir, 7, root);
        using var lib = await TestLibrary.CreateAsync(dir);

        var outcome = await lib.Get<SourceStorageService>().CheckAsync(sourceId, queueScanOnReconnect: false, Ct);

        Assert.NotNull(outcome);
        Assert.Equal(IdentityMatch.NotRecorded, outcome.Check.Match);
        var source = (await lib.Get<ISourceService>().GetAsync(sourceId, Ct))!;
        Assert.Equal(SourceState.Available, source.State);
        Assert.False(source.Identity.IsEmpty);
        Assert.Equal(StorageClass.Fixed, source.StorageClass);
        Assert.NotNull(source.FreeBytes);
    }

    [Fact]
    public async Task A_schema_8_library_is_refused_by_a_schema_7_build_without_changes()
    {
        using var dir = new TestDirectory();
        var lib = await TestLibrary.CreateAsync(dir);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();

        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);

        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(7).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }

    [Fact]
    public async Task Storage_states_are_constrained_by_the_schema()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        Exec(c, "INSERT INTO Sources (id, root_path, root_key, display_name, added_utc) VALUES ('s', 'X:\\a', 'X:\\A', 'a', 1)");
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE Sources SET storage_state = 8"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE Sources SET storage_class = 6"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE Sources SET root_file_id = 'short'"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE Sources SET free_bytes = -1"));
    }

    [Fact]
    public async Task Set_based_availability_equals_the_item_by_item_rule()
    {
        // Every combination of up to three location states: the SQL used for whole-source changes must give exactly what
        // Availability.Combine gives (and what CatalogWriter.RefreshDerivedState writes).
        using var lib = await TestLibrary.CreateAsync();
        var states = Enum.GetValues<AvailabilityStatus>();
        var combos = new List<AvailabilityStatus[]>();
        foreach (var a in states)
        {
            combos.Add([a]);
            foreach (var b in states)
            {
                combos.Add([a, b]);
                foreach (var d in states)
                {
                    combos.Add([a, b, d]);
                }
            }
        }

        using var c = lib.Connections.Open();
        var expected = new Dictionary<string, AvailabilityStatus>();
        var n = 0;
        foreach (var combo in combos)
        {
            var id = Guid.CreateVersion7().ToString("D");
            Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, size_bytes, added_utc, modified_utc) VALUES ($id, 'x', 'X', 1, 1, 1)", ("$id", id));
            foreach (var state in combo)
            {
                var path = $@"C:\combo\{n++}.bin";
                Exec(c, "INSERT INTO FileLocations (id, item_id, kind, path, path_key, availability, added_utc) VALUES ($l, $id, 2, $p, $k, $a, 1)",
                    ("$l", Guid.CreateVersion7().ToString("D")), ("$id", id), ("$p", path), ("$k", PathKey.From(path)), ("$a", (int)state));
            }

            expected[id] = Availability.Combine(combo);
        }

        var empty = Guid.CreateVersion7().ToString("D");
        Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, size_bytes, added_utc, modified_utc, availability) VALUES ($id, 'x', 'X', 1, 1, 1, 1)", ("$id", empty));
        expected[empty] = Availability.Combine([]);

        Exec(c, $"UPDATE LibraryItems SET availability = {SqliteSourceService.CombinedAvailabilitySql}");

        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, availability FROM LibraryItems";
        using var r = cmd.ExecuteReader();
        var checkedCount = 0;
        while (r.Read())
        {
            Assert.Equal(expected[r.GetString(0)], (AvailabilityStatus)r.GetInt32(1));
            checkedCount++;
        }

        Assert.Equal(combos.Count + 1, checkedCount);
    }
}
