using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

/// <summary>Check #2 (CHECK2-035): the five database findings.</summary>
public sealed class Check2DatabaseTests : IDisposable
{
    private static readonly Migration V1 = new(1, "create_a", "CREATE TABLE a (id INTEGER PRIMARY KEY);");
    private static readonly Migration V2 = new(2, "create_b", "CREATE TABLE b (y INTEGER);");

    private readonly TestDirectory _dir = new();
    private readonly AppPaths _paths;
    private readonly SqliteConnectionFactory _factory;
    private readonly FakeClock _clock = new(TestLibrary.Start);

    public Check2DatabaseTests()
    {
        _paths = new AppPaths(_dir.Path);
        _paths.EnsureDirectories();
        _factory = new SqliteConnectionFactory(_paths);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }

    private MigrationRunner Runner() => new(_factory, _paths, _clock, NullLogger<MigrationRunner>.Instance);

    private void Exec(string sql)
    {
        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private LibraryDatabase Database() =>
        new(_factory, Runner(), _paths, _clock, NullLogger<LibraryDatabase>.Instance);

    [Fact]
    public void A_history_row_with_version_zero_is_a_schema_error_not_a_crash()
    {
        Runner().Run([V1]);
        Exec("INSERT INTO schema_migrations (version, name, checksum, applied_utc) VALUES (0, 'bogus', 'x', 0)");
        var error = Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, V2]));
        Assert.Contains("invalid version", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_migration_that_leaves_a_dangling_foreign_key_is_rolled_back()
    {
        Runner().Run([V1]);
        Exec("INSERT INTO a (id) VALUES (1)");
        // Rebuild-style migration that drops the parent rows the child still points to (foreign_keys is ON, so a plain DELETE would fail:
        // the violation is created with the checks deferred, the way a table rebuild does).
        var bad = new Migration(2, "rebuild", """
            CREATE TABLE child (a_id INTEGER NOT NULL REFERENCES a (id));
            INSERT INTO child VALUES (1);
            PRAGMA defer_foreign_keys = ON;
            DELETE FROM a;
            """);
        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, bad]));
        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT count(*) FROM a), (SELECT count(*) FROM sqlite_master WHERE name = 'child'), (SELECT max(version) FROM schema_migrations)";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal((1L, 0L, 1L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
    }

    // Check #2 final re-audit (RA-04): a library that already holds one orphan row must not be locked out of every later migration.
    [Fact]
    public void A_dangling_reference_from_before_the_migration_does_not_block_it()
    {
        var withChild = new Migration(2, "create_child", "CREATE TABLE child (a_id INTEGER NOT NULL REFERENCES a (id));");
        Runner().Run([V1, withChild]);
        Exec("PRAGMA foreign_keys = OFF; INSERT INTO child VALUES (42);"); // the orphan (written with enforcement off, e.g. another tool)
        var next = new Migration(3, "create_b", "CREATE TABLE b (y INTEGER);");

        Runner().Run([V1, withChild, next]);

        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT max(version) FROM schema_migrations), (SELECT count(*) FROM sqlite_master WHERE name = 'b'), (SELECT count(*) FROM child)";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal((3L, 1L, 1L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2))); // applied; the orphan is left for the repair tools
    }

    // RA-04, the other side: with an orphan already present, a migration that adds a further dangling reference is still rolled back.
    [Fact]
    public void A_migration_that_adds_a_dangling_reference_is_rolled_back_even_when_one_already_existed()
    {
        var withChild = new Migration(2, "create_child", "CREATE TABLE child (a_id INTEGER NOT NULL REFERENCES a (id));");
        Runner().Run([V1, withChild]);
        Exec("INSERT INTO a (id) VALUES (1); INSERT INTO child VALUES (1);");
        Exec("PRAGMA foreign_keys = OFF; INSERT INTO child VALUES (42);");
        var bad = new Migration(3, "drops_parent", """
            PRAGMA defer_foreign_keys = ON;
            DELETE FROM a;
            """);

        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, withChild, bad]));
        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT max(version) FROM schema_migrations), (SELECT count(*) FROM a)";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal((2L, 1L), (r.GetInt64(0), r.GetInt64(1)));
    }

    // Check #2 safety re-audit (round 4, RA-04): the earlier fix compared violations only after the migration; a migration that copies
    // or rebuilds the table holding the orphan failed on the copy first (foreign keys are enforced per statement).
    [Fact]
    public void A_migration_that_copies_a_table_holding_a_pre_existing_orphan_still_applies()
    {
        var withChild = new Migration(2, "create_child", "CREATE TABLE child (a_id INTEGER NOT NULL REFERENCES a (id));");
        Runner().Run([V1, withChild]);
        Exec("INSERT INTO a (id) VALUES (1); INSERT INTO child VALUES (1);");
        Exec("PRAGMA foreign_keys = OFF; INSERT INTO child VALUES (42);");
        var copy = new Migration(3, "copy_child", """
            CREATE TABLE child_copy (a_id INTEGER NOT NULL REFERENCES a (id)) STRICT;
            INSERT INTO child_copy SELECT a_id FROM child;
            """);

        Runner().Run([V1, withChild, copy]);

        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT max(version) FROM schema_migrations), (SELECT count(*) FROM child_copy), (SELECT count(*) FROM child)";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal((3L, 2L, 2L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
    }

    [Fact]
    public void A_migration_that_rebuilds_a_table_holding_a_pre_existing_orphan_still_applies()
    {
        var withChild = new Migration(2, "create_child", "CREATE TABLE child (a_id INTEGER NOT NULL REFERENCES a (id), n TEXT);");
        Runner().Run([V1, withChild]);
        Exec("INSERT INTO a (id) VALUES (1); INSERT INTO child VALUES (1, 'x');");
        Exec("PRAGMA foreign_keys = OFF; INSERT INTO child VALUES (42, 'orphan');");
        var rebuild = new Migration(3, "rebuild_child", """
            CREATE TABLE child_v3 (a_id INTEGER NOT NULL REFERENCES a (id), n TEXT NOT NULL DEFAULT '') STRICT;
            INSERT INTO child_v3 (a_id, n) SELECT a_id, coalesce(n, '') FROM child;
            DROP TABLE child;
            ALTER TABLE child_v3 RENAME TO child;
            """);

        Runner().Run([V1, withChild, rebuild]);

        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT max(version) FROM schema_migrations), (SELECT count(*) FROM child), (SELECT count(*) FROM pragma_foreign_key_check)";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal((3L, 2L, 1L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2))); // applied; the one orphan is still the only violation
    }

    // With an orphan present, a migration whose copy adds a dangling reference to a parent that existed before is still rolled back.
    [Fact]
    public void A_copying_migration_that_also_drops_a_referenced_parent_is_rolled_back_with_an_orphan_present()
    {
        var withChild = new Migration(2, "create_child", "CREATE TABLE child (a_id INTEGER NOT NULL REFERENCES a (id));");
        Runner().Run([V1, withChild]);
        Exec("INSERT INTO a (id) VALUES (1); INSERT INTO child VALUES (1);");
        Exec("PRAGMA foreign_keys = OFF; INSERT INTO child VALUES (42);");
        var bad = new Migration(3, "copy_and_drop_parent", """
            CREATE TABLE child_copy (a_id INTEGER NOT NULL REFERENCES a (id)) STRICT;
            INSERT INTO child_copy SELECT a_id FROM child;
            PRAGMA defer_foreign_keys = ON;
            DELETE FROM a WHERE id = 1;
            """);

        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, withChild, bad]));
        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT (SELECT max(version) FROM schema_migrations), (SELECT count(*) FROM a), (SELECT count(*) FROM sqlite_master WHERE name = 'child_copy')";
        using var r = cmd.ExecuteReader();
        r.Read();
        Assert.Equal((2L, 1L, 0L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
    }

    [Fact]
    public void A_failing_migration_does_not_write_a_new_full_backup_on_every_start()
    {
        Runner().Run([V1]);
        var failing = new Migration(2, "fails", "CREATE TABLE b (y INTEGER); SELECT * FROM missing_table;");
        for (var start = 0; start < 3; start++)
        {
            _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
            Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));
        }

        Assert.Single(Directory.GetFiles(_paths.DatabaseBackupsDirectory, "archivex-v1-before-v2-*.db"));
    }

    /// <summary>
    /// The same database must fingerprint the same on every start, whether or not a connection happened to checkpoint its WAL in
    /// between (closing the last connection does; in tests any parallel test's ClearAllPools does). This failed intermittently under
    /// load before the WAL was checkpointed ahead of the backup decision.
    /// </summary>
    [Fact]
    public void A_checkpoint_between_two_failed_starts_does_not_cause_a_second_backup()
    {
        Runner().Run([V1]);
        Exec("INSERT INTO a (id) VALUES (1)"); // committed, still in the WAL of a pooled connection
        var failing = new Migration(2, "fails", "CREATE TABLE b (y INTEGER); SELECT * FROM missing_table;");
        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));

        Thread.Sleep(50);
        SqliteConnection.ClearAllPools(); // the last connection closes and checkpoints
        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));

        Assert.Single(Directory.GetFiles(_paths.DatabaseBackupsDirectory, "archivex-v1-before-v2-*.db"));
    }

    [Fact]
    public void A_changed_database_gets_a_fresh_pre_migration_backup()
    {
        Runner().Run([V1]);
        var failing = new Migration(2, "fails", "SELECT * FROM missing_table;");
        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));
        Thread.Sleep(50);
        Exec("INSERT INTO a (id) VALUES (7)"); // the library was used again (for example with the previous version)
        SqliteConnection.ClearAllPools();
        File.SetLastWriteTimeUtc(_paths.DatabaseFile, DateTime.UtcNow.AddMinutes(1));
        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));
        Assert.Equal(2, Directory.GetFiles(_paths.DatabaseBackupsDirectory, "archivex-v1-before-v2-*.db").Length);
    }

    [Fact]
    public void Connections_limit_the_wal_file_size()
    {
        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_size_limit";
        Assert.Equal(64L * 1024 * 1024, (long)cmd.ExecuteScalar()!);
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("backup")]
    public async Task A_missing_database_of_an_existing_library_is_not_replaced_by_an_empty_one(string evidence)
    {
        if (evidence == "marker")
        {
            File.WriteAllText(Path.Combine(_paths.Root, ArchiveX.Infrastructure.Versioning.JsonDataVersionMarkerStore.FileName), "{}");
        }
        else
        {
            File.WriteAllBytes(Path.Combine(_paths.DatabaseBackupsDirectory, "archivex-manual-20261101.db"), [1, 2, 3]);
        }

        using var database = Database();
        await database.InitializeAsync(TestContext.Current.CancellationToken);

        Assert.Equal(DatabaseState.Failed, database.State);
        Assert.Equal(DatabaseFailureKind.Damaged, database.FailureKind);
        Assert.False(File.Exists(_paths.DatabaseFile) && new FileInfo(_paths.DatabaseFile).Length > 0); // no empty library was created
        Assert.NotNull(LibraryMarkers.ReadDamage(_paths));
    }

    [Fact]
    public async Task A_first_start_without_any_evidence_still_creates_a_new_library()
    {
        using var database = Database();
        await database.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DatabaseState.Ready, database.State);
    }

    [Fact]
    public async Task Accepting_on_the_recovery_page_starts_an_empty_library_deliberately()
    {
        File.WriteAllText(Path.Combine(_paths.Root, ArchiveX.Infrastructure.Versioning.JsonDataVersionMarkerStore.FileName), "{}");
        using (var first = Database())
        {
            await first.InitializeAsync(TestContext.Current.CancellationToken);
            Assert.Equal(DatabaseState.Failed, first.State);
        }

        var damage = LibraryMarkers.ReadDamage(_paths)!;
        LibraryMarkers.WriteDamage(_paths, damage with { AcceptedUtc = _clock.UtcNow });
        using var second = Database();
        await second.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DatabaseState.Ready, second.State);
        Assert.Null(LibraryMarkers.ReadDamage(_paths)); // the new library is checked normally from now on
    }
    /// <summary>Round 2 (independent review): another database copied in with an older modified time gets its own backup.</summary>
    [Fact]
    public void A_different_database_with_an_older_time_does_not_reuse_the_backup()
    {
        Runner().Run([V1]);
        var failing = new Migration(2, "fails", "SELECT * FROM missing_table;");
        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));
        Exec("INSERT INTO a (id) VALUES (42)"); // now a different database…
        SqliteConnection.ClearAllPools();
        File.SetLastWriteTimeUtc(_paths.DatabaseFile, DateTime.UtcNow.AddDays(-30)); // …that looks older than the backup
        if (File.Exists(_paths.DatabaseFile + "-wal"))
        {
            File.SetLastWriteTimeUtc(_paths.DatabaseFile + "-wal", DateTime.UtcNow.AddDays(-30));
        }

        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));
        Assert.Equal(2, Directory.GetFiles(_paths.DatabaseBackupsDirectory, "archivex-v1-before-v2-*.db").Length);
    }
}
