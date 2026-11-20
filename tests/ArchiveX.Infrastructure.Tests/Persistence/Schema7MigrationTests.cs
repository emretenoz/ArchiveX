using ArchiveX.Application.Catalog;
using ArchiveX.Application.Media;
using ArchiveX.Domain.Media;
using ArchiveX.Domain.Search;
using ArchiveX.Infrastructure.Catalog;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>
/// Phase 13 schema 7 (migration 0007): libraries created by every earlier schema upgrade additively, keep their rows, get the
/// media defaults (analysis on, locations not stored) without overriding a choice already made, and a schema-7 library is
/// refused untouched by a build that only knows schema 6.
/// </summary>
public class Schema7MigrationTests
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

    private static Guid CreateOldLibrary(TestDirectory dir, int schema, string? presetAnalysis = null)
    {
        var paths = new AppPaths(dir.Combine("appdata"));
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        Assert.Equal(schema, runner.Run(EmbeddedMigrations.All.Take(schema).ToList()).ToVersion);
        var id = Guid.CreateVersion7();
        using (var c = factory.Open())
        {
            Exec(c, "INSERT INTO LibraryItems (id, display_name, sort_name, extension, size_bytes, added_utc, modified_utc) VALUES ($id, 'yaz.jpg', 'YAZ.JPG', 'jpg', 10, 1, 1)",
                ("$id", id.ToString("D")));
            Exec(c, "INSERT INTO Metadata (item_id, key, value) VALUES ($id, 'media.width', '640')", ("$id", id.ToString("D")));
            if (presetAnalysis is not null)
            {
                Exec(c, "INSERT INTO Settings (key, value) VALUES ('media.analysis.enabled', $v)", ("$v", presetAnalysis));
            }
        }

        SqliteConnection.ClearAllPools();
        return id;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Every_earlier_schema_upgrades_additively(int schema)
    {
        using var dir = new TestDirectory();
        var id = CreateOldLibrary(dir, schema);

        using var lib = await TestLibrary.CreateAsync(dir);

        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion); // 7, plus later migrations (Phase 15: 8)
        using (var c = lib.Connections.Open())
        {
            Assert.Equal("yaz.jpg", Scalar(c, "SELECT display_name FROM LibraryItems"));
            Assert.Equal("640", Scalar(c, "SELECT value FROM Metadata WHERE key = 'media.width'")); // Phase 5 facts kept
            Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM MediaInfo"));
            Assert.Equal("1", Scalar(c, "SELECT value FROM Settings WHERE key = 'media.analysis.enabled'"));
            Assert.Equal("0", Scalar(c, "SELECT value FROM Settings WHERE key = 'media.location.store'"));
            Assert.Equal(11L, Scalar(c, "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND tbl_name = 'MediaInfo' AND name LIKE 'IX_%'"));
            Assert.Equal("ok", Scalar(c, "PRAGMA integrity_check"));
            Assert.Equal(0L, Scalar(c, "SELECT count(*) FROM pragma_foreign_key_check"));
        }

        var pending = await lib.Catalog.QueryItemsAsync(new ItemQuery { Where = SearchSyntax.Parse("media:pending").Expression }, Ct);
        Assert.Equal(id, Assert.Single(pending.Items).Id);
    }

    [Fact]
    public async Task A_choice_made_before_the_upgrade_is_kept()
    {
        using var dir = new TestDirectory();
        CreateOldLibrary(dir, 6, presetAnalysis: "0");

        using var lib = await TestLibrary.CreateAsync(dir);

        Assert.False(await lib.Get<IMediaCatalog>().IsEnabledAsync(Ct));
    }

    [Fact]
    public async Task A_schema_7_library_is_refused_by_a_schema_6_build_without_changes()
    {
        using var dir = new TestDirectory();
        AppPaths paths;
        var lib = await TestLibrary.CreateAsync(dir);
        paths = lib.Paths;
        lib.CloseKeepingFiles();

        var before = File.ReadAllBytes(paths.DatabaseFile);
        var runner = new MigrationRunner(new SqliteConnectionFactory(paths), paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);

        Assert.ThrowsAny<Exception>(() => runner.Run(EmbeddedMigrations.All.Take(6).ToList()));
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, File.ReadAllBytes(paths.DatabaseFile));
    }

    [Fact]
    public async Task Media_records_follow_their_item_and_never_outlive_it()
    {
        using var lib = await TestLibrary.CreateAsync();
        var item = await lib.AddReferencedAsync("a.jpg");
        var media = lib.Get<IMediaCatalog>();
        await media.SaveAsync([new MediaResult(item.Id, "m1|x", new MediaAnalysis { State = MediaAnalysisState.Analyzed, Width = 10, Height = 5 })], Ct);
        Assert.NotNull(await media.GetAsync(item.Id, Ct));

        using (var c = lib.Connections.Open())
        {
            // Copies first (they restrict deletion); the media record must then go with the item by itself.
            Exec(c, "DELETE FROM FileLocations WHERE item_id = $id", ("$id", item.Id.ToString("D")));
            Exec(c, "DELETE FROM LibraryItems WHERE id = $id", ("$id", item.Id.ToString("D")));
        }

        Assert.Null(await media.GetAsync(item.Id, Ct));
        _ = typeof(SqliteMediaCatalog);
    }
}
