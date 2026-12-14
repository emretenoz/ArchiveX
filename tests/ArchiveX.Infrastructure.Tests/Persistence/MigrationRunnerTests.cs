using System.Security.Cryptography;
using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Paths;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace ArchiveX.Infrastructure.Tests.Persistence;

public sealed class MigrationRunnerTests : IDisposable
{
    private static readonly Migration V1 = new(1, "create_a", "CREATE TABLE a (x INTEGER);");
    private static readonly Migration V2 = new(2, "create_b", "CREATE TABLE b (y INTEGER);");

    private readonly TestDirectory _dir = new();
    private readonly AppPaths _paths;
    private readonly SqliteConnectionFactory _factory;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 11, 16, 10, 0, 0, TimeSpan.Zero));

    public MigrationRunnerTests()
    {
        _paths = new AppPaths(_dir.Path);
        _factory = new SqliteConnectionFactory(_paths);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();
    }

    private MigrationRunner Runner() => new(_factory, _paths, _clock, NullLogger<MigrationRunner>.Instance);

    private long Scalar(string sql)
    {
        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private bool TableExists(string name) =>
        Scalar($"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{name}'") == 1;

    private string FileHash()
    {
        SqliteConnection.ClearAllPools();
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_paths.DatabaseFile)));
    }

    [Fact]
    public void Fresh_database_gets_all_migrations_without_backup()
    {
        var result = Runner().Run([V1, V2]);

        Assert.Equal(0, result.FromVersion);
        Assert.Equal(2, result.ToVersion);
        Assert.Null(result.BackupPath);
        Assert.True(TableExists("a"));
        Assert.True(TableExists("b"));
        Assert.Equal(2, Scalar("PRAGMA user_version"));
        Assert.Equal(2, Scalar("SELECT count(*) FROM schema_migrations"));
    }

    [Fact]
    public void Running_again_is_a_no_op()
    {
        Runner().Run([V1, V2]);

        var second = Runner().Run([V1, V2]);

        Assert.False(second.Applied);
        Assert.Equal(2, Scalar("SELECT count(*) FROM schema_migrations"));
    }

    [Fact]
    public void Wal_journal_mode_is_enabled()
    {
        Runner().Run([V1]);

        using var c = _factory.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", (string)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void Existing_database_is_backed_up_before_new_migrations()
    {
        Runner().Run([V1]);
        using (var c = _factory.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO a VALUES (42)";
            cmd.ExecuteNonQuery();
        }

        var result = Runner().Run([V1, V2]);

        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        Assert.StartsWith(_paths.DatabaseBackupsDirectory, result.BackupPath, StringComparison.OrdinalIgnoreCase);
        using var backup = new SqliteConnection($"Data Source={result.BackupPath};Mode=ReadOnly;Pooling=False");
        backup.Open();
        using var query = backup.CreateCommand();
        query.CommandText = "SELECT x FROM a";
        Assert.Equal(42L, query.ExecuteScalar());
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE name = 'b'";
        Assert.Equal(0L, query.ExecuteScalar());
    }

    [Fact]
    public void Failing_migration_rolls_back_completely()
    {
        Runner().Run([V1]);
        var broken = new Migration(2, "broken", "CREATE TABLE c (z INTEGER); INSERT INTO does_not_exist VALUES (1);");

        var ex = Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, broken]));

        Assert.Contains("rolled back", ex.Message, StringComparison.Ordinal);
        Assert.False(TableExists("c"));
        Assert.Equal(1, Scalar("PRAGMA user_version"));
        Assert.Equal(1, Scalar("SELECT max(version) FROM schema_migrations"));
    }

    [Fact]
    public void Database_from_newer_version_is_refused_and_left_untouched()
    {
        Runner().Run([V1, V2]);
        var before = FileHash();

        var ex = Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1]));

        Assert.Contains("Update ArchiveX", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, FileHash());
        Assert.False(Directory.Exists(_paths.DatabaseBackupsDirectory) && Directory.GetFiles(_paths.DatabaseBackupsDirectory).Length > 0);
    }

    [Fact]
    public void Edited_migration_script_is_detected()
    {
        Runner().Run([V1]);
        var edited = new Migration(1, "create_a", "CREATE TABLE a (x INTEGER, extra TEXT);");

        var ex = Assert.Throws<DatabaseSchemaException>(() => Runner().Run([edited, V2]));

        Assert.Contains("does not match", ex.Message, StringComparison.Ordinal);
        Assert.False(TableExists("b"));
    }

    [Fact]
    public void Foreign_sqlite_file_is_not_modified()
    {
        using (var c = _factory.Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE someone_elses (id INTEGER)";
            cmd.ExecuteNonQuery();
        }

        var before = FileHash();

        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1]));

        Assert.Equal(before, FileHash());
        Assert.False(TableExists("schema_migrations"));
    }

    [Fact]
    public void Gaps_in_migration_numbering_are_rejected() =>
        Assert.Throws<InvalidOperationException>(() => Runner().Run([V1, new Migration(3, "gap", "SELECT 1;")]));

    [Fact]
    public void Checksum_ignores_line_ending_style() =>
        Assert.Equal(new Migration(1, "x", "A;\r\nB;").Checksum, new Migration(1, "x", "A;\nB;").Checksum);

    [Fact]
    public void Embedded_migrations_are_discovered_in_order()
    {
        var all = EmbeddedMigrations.All;

        Assert.NotEmpty(all);
        Assert.Equal(Enumerable.Range(1, all.Count), all.Select(m => m.Version));
        Assert.Equal("initial_schema", all[0].Name);
    }

    [Fact]
    public void Upgrade_from_version_2_keeps_existing_data_and_takes_a_backup()
    {
        var all = EmbeddedMigrations.All;
        Assert.True(all.Count >= 3);
        Runner().Run(all.Take(2).ToArray());

        using (var c = _factory.Open())
        using (var cmd = c.CreateCommand())
        {
            // Data shaped exactly like a version-2 library: an item, a tag, a manual collection with a member.
            cmd.CommandText = """
                INSERT INTO LibraryItems (id, display_name, sort_name, extension, added_utc, modified_utc) VALUES ('i1', 'Tapu.pdf', 'TAPU.PDF', 'pdf', 1, 1);
                INSERT INTO Tags (id, name, name_key, color) VALUES ('t1', 'Ev', 'EV', '#00FF00');
                INSERT INTO ItemTags (item_id, tag_id) VALUES ('i1', 't1');
                INSERT INTO Collections (id, name, created_utc, modified_utc) VALUES ('c1', 'Belgeler', 1, 1);
                INSERT INTO CollectionItems (collection_id, item_id, added_utc) VALUES ('c1', 'i1', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var result = Runner().Run(all);

        Assert.Equal(2, result.FromVersion);
        Assert.Equal(all.Count, result.ToVersion);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Equal(1, Scalar("SELECT count(*) FROM LibraryItems WHERE id = 'i1' AND display_name = 'Tapu.pdf'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM ItemTags WHERE item_id = 'i1' AND tag_id = 't1'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM CollectionItems WHERE collection_id = 'c1' AND item_id = 'i1'"));
        Assert.Equal(0, Scalar("SELECT is_smart FROM Collections WHERE id = 'c1'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_LibraryItems_Extension'"));
        Assert.Equal(4, Scalar("SELECT count(*) FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'TR_Collection%'"));
    }

    [Fact]
    public void UniquePath_never_returns_an_existing_file()
    {
        var path = _dir.Combine("backup.db");
        File.WriteAllText(path, "x");

        var unique = MigrationRunner.UniquePath(path);

        Assert.NotEqual(path, unique);
        Assert.False(File.Exists(unique));
    }

    /// <summary>
    /// Check #2: with the whole script in one command, a statement failing after an ALTER TABLE was skipped silently and the migration
    /// recorded as applied (seen while adding schema 15). Every statement now runs on its own; any failure rolls the migration back.
    /// </summary>
    [Theory]
    [InlineData("INSERT INTO no_such_table VALUES (1);")]
    [InlineData("CREATE TABLE c (z INTEGER CHECK (z > 0)) STRICT; INSERT INTO c VALUES (-1);")]
    [InlineData("SELECT * FROM no_such_table;")]
    public void A_statement_failing_after_an_alter_table_rolls_the_whole_migration_back(string tail)
    {
        Runner().Run([V1]);
        var failing = new Migration(2, "alter_then_fail", "ALTER TABLE a ADD COLUMN w INTEGER NOT NULL DEFAULT 0;" + Environment.NewLine + tail);

        Assert.Throws<DatabaseSchemaException>(() => Runner().Run([V1, failing]));

        Assert.Equal(1, Scalar("SELECT max(version) FROM schema_migrations"));
        Assert.Equal(0, Scalar("SELECT count(*) FROM pragma_table_info('a') WHERE name = 'w'"));
        Assert.False(TableExists("c"));
    }

    [Fact]
    public void Scripts_are_split_where_sqlite_ends_a_statement()
    {
        const string Script = """
            -- a comment; with a semicolon
            CREATE TABLE t (x TEXT DEFAULT 'a;b'); /* block; comment */
            CREATE TRIGGER tr AFTER INSERT ON t BEGIN
                UPDATE t SET x = 'c;d' WHERE rowid = new.rowid;
                DELETE FROM t WHERE x = ';';
            END;
            INSERT INTO t (x) VALUES ('e');
            -- trailing comment only
            """;

        // Every embedded script applies, statement by statement, to a fresh library (this also opens SQLite for sqlite3_complete).
        var result = Runner().Run(EmbeddedMigrations.All);
        Assert.Equal(EmbeddedMigrations.All.Count, result.ToVersion);

        var statements = MigrationRunner.Statements(Script);

        Assert.Equal(3, statements.Count);
        Assert.Contains("CREATE TABLE t (x TEXT DEFAULT 'a;b');", statements[0], StringComparison.Ordinal);
        Assert.Contains("DELETE FROM t WHERE x = ';';", statements[1], StringComparison.Ordinal);
        Assert.EndsWith("END;", statements[1], StringComparison.Ordinal);
        Assert.Contains("INSERT INTO t (x) VALUES ('e');", statements[2], StringComparison.Ordinal);
    }
}
