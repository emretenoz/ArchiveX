using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

public class LibraryDatabaseTests
{
    private static readonly string[] ExpectedTables =
    [
        "LibraryItems", "FileLocations", "ManagedBlobs", "Sources", "Collections", "CollectionItems", "Tags", "ItemTags",
        "FileVersions", "Metadata", "IndexDocuments", "ItemSearch", "ImportJobs", "BackgroundJobs", "IntegrityChecks",
        "ActivityLog", "Settings", "schema_migrations",
    ];

    [Fact]
    public async Task Initialize_creates_every_core_table()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                tables.Add(r.GetString(0));
            }
        }

        Assert.All(ExpectedTables, t => Assert.Contains(t, tables));
        Assert.Equal(DatabaseState.Ready, lib.Database.State);
        Assert.Equal(EmbeddedMigrations.All.Count, lib.Database.SchemaVersion);
    }

    [Fact]
    public async Task Connections_enforce_foreign_keys_and_durable_settings()
    {
        using var lib = await TestLibrary.CreateAsync();
        using var c = lib.Connections.Open();
        using var cmd = c.CreateCommand();

        cmd.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, cmd.ExecuteScalar());
        cmd.CommandText = "PRAGMA synchronous";
        Assert.Equal(2L, cmd.ExecuteScalar()); // FULL
        cmd.CommandText = "PRAGMA busy_timeout";
        Assert.Equal(5000L, cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Fresh_database_passes_integrity_check()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("a.txt");

        var report = await lib.Database.CheckIntegrityAsync(TestContext.Current.CancellationToken);

        Assert.True(report.IsHealthy, string.Join("; ", report.Problems));
    }

    [Fact]
    public async Task Integrity_check_reports_unindexed_items()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("a.txt");
        using (var c = lib.Connections.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM ItemSearch; DELETE FROM IndexDocuments;";
            cmd.ExecuteNonQuery();
        }

        var report = await lib.Database.CheckIntegrityAsync(TestContext.Current.CancellationToken);

        Assert.False(report.IsHealthy);
        Assert.Contains(report.Problems, p => p.Contains("not indexed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Backup_creates_a_readable_copy_and_never_overwrites()
    {
        using var lib = await TestLibrary.CreateAsync();
        await lib.AddReferencedAsync("kept.txt");
        var target = lib.Directory.Combine("export", "library-backup.db");

        await lib.Database.BackupAsync(target, TestContext.Current.CancellationToken);

        using (var copy = new SqliteConnection($"Data Source={target};Mode=ReadOnly;Pooling=False"))
        {
            copy.Open();
            using var cmd = copy.CreateCommand();
            cmd.CommandText = "SELECT display_name FROM LibraryItems";
            Assert.Equal("kept.txt", cmd.ExecuteScalar());
        }

        await Assert.ThrowsAsync<IOException>(() => lib.Database.BackupAsync(target, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Failed_initialization_is_reported_and_blocks_catalog_access()
    {
        using var dir = new TestDirectory();
        var paths = new AppPaths(dir.Path);
        paths.EnsureDirectories();
        var factory = new SqliteConnectionFactory(paths);
        using (var c = factory.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE not_archivex (id INTEGER)";
            cmd.ExecuteNonQuery();
        }

        using var database = new LibraryDatabase(factory,
            new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance),
            paths, new FakeClock(TestLibrary.Start), NullLogger<LibraryDatabase>.Instance);

        await database.InitializeAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DatabaseState.Failed, database.State);
        Assert.NotNull(database.FailureReason);
        var executor = new SqliteExecutor(factory, database);
        var catalog = new ArchiveX.Infrastructure.Catalog.SqliteLibraryCatalog(executor, new FakeClock(TestLibrary.Start), NullLogger<ArchiveX.Infrastructure.Catalog.SqliteLibraryCatalog>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CountItemsAsync(new ItemQuery(), TestContext.Current.CancellationToken));
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Catalog_survives_restart()
    {
        var dir = new TestDirectory();
        var first = await TestLibrary.CreateAsync(dir);
        var id = (await first.AddReferencedAsync("persisted.pdf", description: "Kalıcı")).Id;
        first.CloseKeepingFiles(); // simulated app exit: database closed, files kept

        using var second = await TestLibrary.CreateAsync(dir);
        var item = await second.Catalog.GetItemAsync(id, TestContext.Current.CancellationToken);

        Assert.NotNull(item);
        Assert.Equal("persisted.pdf", item.DisplayName);
        Assert.Equal("Kalıcı", item.Description);
        Assert.Single(await second.Search.SearchAsync(new SearchRequest("kalici"), TestContext.Current.CancellationToken));
    }
}
