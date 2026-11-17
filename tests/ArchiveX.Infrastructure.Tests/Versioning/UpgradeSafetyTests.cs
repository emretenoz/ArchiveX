using System.Security.Cryptography;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Versioning;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Infrastructure.Versioning;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Versioning;

/// <summary>
/// Controlled upgrade fixtures (Phase 7): an "older build" is simulated by opening the library with only the first
/// migrations, then the current build opens the same data directory. Synthetic data only, isolated temp directories.
/// </summary>
public sealed class UpgradeSafetyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);
    private readonly TestDirectory _dir = new();
    private readonly AppPaths _paths;
    private readonly FakeClock _clock = new(Now);

    public UpgradeSafetyTests()
    {
        _paths = new AppPaths(_dir.Combine("data"));
        _paths.EnsureDirectories();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }

    private LibraryDatabase Open(IReadOnlyList<Migration> migrations, out SqliteConnectionFactory factory)
    {
        factory = new SqliteConnectionFactory(_paths);
        var runner = new MigrationRunner(factory, _paths, _clock, NullLogger<MigrationRunner>.Instance);
        return new LibraryDatabase(factory, runner, _paths, _clock, NullLogger<LibraryDatabase>.Instance, migrations);
    }

    private static string Sha256(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Exec(SqliteConnectionFactory factory, string sql)
    {
        using var c = factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long Count(SqliteConnectionFactory factory, string sql)
    {
        using var c = factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task Upgrade_from_an_older_schema_keeps_records_and_vault_bytes_and_backs_up_first()
    {
        // "Older build": schema 3, synthetic catalog rows, a managed blob and settings in the same data root.
        var older = EmbeddedMigrations.All.Take(3).ToArray();
        using (var db = Open(older, out var f))
        {
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DatabaseState.Ready, db.State);
            Exec(f, "INSERT INTO LibraryItems (id, display_name, sort_name, extension, size_bytes, added_utc, modified_utc) " +
                    "VALUES ('11111111-1111-1111-1111-111111111111', 'Synthetic.txt', 'synthetic.txt', 'txt', 12, 1, 1)");
            Exec(f, "INSERT INTO Collections (id, name, created_utc, modified_utc) VALUES ('22222222-2222-2222-2222-222222222222', 'Fixture', 1, 1)");
            Exec(f, "INSERT INTO CollectionItems (collection_id, item_id, added_utc) VALUES ('22222222-2222-2222-2222-222222222222', '11111111-1111-1111-1111-111111111111', 1)");
        }

        SqliteConnection.ClearAllPools();
        var blob = Path.Combine(_paths.DefaultVaultDirectory, "blobs", "ab", "synthetic-blob");
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        await File.WriteAllTextAsync(blob, "synthetic managed bytes", TestContext.Current.CancellationToken);
        File.SetAttributes(blob, FileAttributes.ReadOnly);
        await File.WriteAllTextAsync(_paths.SettingsFile, "{\"Theme\":\"Dark\"}", TestContext.Current.CancellationToken);
        var blobHash = Sha256(blob);
        var settingsHash = Sha256(_paths.SettingsFile);
        var backupsBefore = Directory.GetFiles(_paths.DatabaseBackupsDirectory, "*.db").Length;

        // "Newer build": every migration.
        using (var db = Open(EmbeddedMigrations.All, out var f))
        {
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DatabaseState.Ready, db.State);
            Assert.Equal(EmbeddedMigrations.All.Count, db.SchemaVersion);
            Assert.Equal(1, Count(f, "SELECT count(*) FROM LibraryItems WHERE display_name = 'Synthetic.txt'"));
            Assert.Equal(1, Count(f, "SELECT count(*) FROM CollectionItems"));
            Assert.Equal(1, Count(f, "SELECT count(*) FROM Collections WHERE name = 'Fixture'"));
        }

        Assert.Equal(blobHash, Sha256(blob));
        Assert.Equal(settingsHash, Sha256(_paths.SettingsFile));
        var backups = Directory.GetFiles(_paths.DatabaseBackupsDirectory, "*.db");
        Assert.Equal(backupsBefore + 1, backups.Length);
        Assert.All(backups, b => Assert.True(File.Exists(b + ".manifest.json"), "Phase 10: a pre-migration backup is described by a manifest"));
        Assert.Empty(Directory.GetFiles(_paths.DatabaseBackupsDirectory, "*.partial"));
    }

    [Fact]
    public async Task Older_build_never_modifies_a_newer_database()
    {
        using (var db = Open(EmbeddedMigrations.All, out _))
        {
            await db.InitializeAsync(TestContext.Current.CancellationToken);
        }

        SqliteConnection.ClearAllPools();
        var before = Sha256(_paths.DatabaseFile);

        using (var db = Open(EmbeddedMigrations.All.Take(2).ToArray(), out _))
        {
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DatabaseState.Failed, db.State);
            Assert.Contains("supports up to 2", db.FailureReason, StringComparison.Ordinal);
        }

        SqliteConnection.ClearAllPools();
        Assert.Equal(before, Sha256(_paths.DatabaseFile));
    }

    [Fact]
    public async Task Refused_database_is_not_opened_or_touched()
    {
        using (var db = Open(EmbeddedMigrations.All, out _))
        {
            await db.InitializeAsync(TestContext.Current.CancellationToken);
        }

        SqliteConnection.ClearAllPools();
        var before = Sha256(_paths.DatabaseFile);
        var written = File.GetLastWriteTimeUtc(_paths.DatabaseFile);

        using (var db = Open(EmbeddedMigrations.All, out _))
        {
            db.RefuseToOpen("written by a newer ArchiveX");
            await db.InitializeAsync(TestContext.Current.CancellationToken);

            Assert.Equal(DatabaseState.Failed, db.State);
            Assert.Equal("written by a newer ArchiveX", db.FailureReason);
            Assert.Equal(EmbeddedMigrations.All.Count, db.SupportedSchemaVersion);
        }

        Assert.Equal(before, Sha256(_paths.DatabaseFile));
        Assert.Equal(written, File.GetLastWriteTimeUtc(_paths.DatabaseFile));
    }

    [Fact]
    public async Task Startup_sequence_blocks_data_marked_by_a_newer_version_and_records_upgrades()
    {
        var store = new JsonDataVersionMarkerStore(_paths);
        var service = new DataCompatibilityService(store, _paths, _clock, NullLogger<DataCompatibilityService>.Instance);
        var schema = EmbeddedMigrations.All.Count;

        // First start with 0.0.9: new directory, opened, recorded.
        Assert.Equal(DataCompatibilityKind.NewDataDirectory, service.Check(AppVersion.Parse("0.0.9"), schema).Kind);
        using (var db = Open(EmbeddedMigrations.All, out _))
        {
            await db.InitializeAsync(TestContext.Current.CancellationToken);
            service.RecordOpened(AppVersion.Parse("0.0.9"), db.SchemaVersion);
        }

        // Upgrade to 0.1.0-preview.
        Assert.Equal(DataCompatibilityKind.Upgrade, service.Check(AppVersion.Parse("0.1.0-preview"), schema).Kind);
        service.RecordOpened(AppVersion.Parse("0.1.0-preview"), schema);

        // A future version raised the schema: the current build must refuse before touching the database.
        var marker = store.Read().Marker!;
        store.Write(marker with { LastAppVersion = "0.2.0", HighestAppVersion = "0.2.0", SchemaVersion = schema + 1 });
        SqliteConnection.ClearAllPools();
        var before = Sha256(_paths.DatabaseFile);
        var result = service.Check(AppVersion.Parse("0.1.0-preview"), schema);

        Assert.False(result.CanOpen);
        Assert.Equal(DataCompatibilityKind.BlockedNewerData, result.Kind);
        Assert.Equal(before, Sha256(_paths.DatabaseFile));
        Assert.Equal(["0.0.9", "0.1.0-preview"], store.Read().Marker!.History.Select(h => h.AppVersion));
    }
}
