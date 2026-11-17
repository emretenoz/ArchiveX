using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Audit AUD-001: an I/O error <i>after</i> the restored copy has been renamed into place (for example the drive is full when
/// the journal is updated) must not run the "put everything back" rollback. The restored database is already live, so moving
/// the previous database's <c>-wal</c>/<c>-shm</c> back would pair them with a different database file.
/// </summary>
public class RestoreFailureAfterRenameTests
{
    /// <summary>
    /// Leaves the library folder as a process that was killed or crashed leaves it: the database file plus a <c>-wal</c> that
    /// still holds frames. (A clean exit checkpoints and removes the WAL; a restore is typically wanted after an unclean one.)
    /// </summary>
    private static async Task<(TestDirectory Dir, AppPathsSnapshot State)> ArrangeAsync()
    {
        var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        await BackupRestoreTests.SeedAsync(lib, referenced: 30, imported: 0);
        var health = lib.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        var atBackup = BackupRestoreTests.Fingerprint(lib.Paths.DatabaseFile);
        await lib.AddReferencedAsync("newer-1.txt");
        await lib.AddReferencedAsync("newer-2.txt");
        await health.ScheduleRestoreAsync(backup, Ct);
        var current = BackupRestoreTests.Fingerprint(lib.Paths.DatabaseFile); // also closes idle pooled connections (checkpoint)

        // Writes after the last checkpoint stay in the WAL. Tags without assignments are not part of the fingerprint.
        // SQLite removes the WAL when the last connection closes, and SqliteConnection.ClearAllPools() is process-wide (other
        // tests call it while this one runs): an unpooled connection of our own keeps the WAL in place until it is copied.
        var paths = lib.Paths;
        var snapshot = dir.Combine("as-killed");
        Directory.CreateDirectory(snapshot);
        using (var pin = new SqliteConnection($"Data Source={paths.DatabaseFile};Pooling=False"))
        {
            pin.Open();
            using (var touch = pin.CreateCommand())
            {
                touch.CommandText = "SELECT count(*) FROM sqlite_master";
                touch.ExecuteScalar();
            }

            for (var i = 0; i < 40; i++)
            {
                await lib.Tags.CreateAsync("wal-only-" + i, null, Ct);
            }

            CopyShared(paths.DatabaseFile, Path.Combine(snapshot, "db"));
            CopyShared(paths.DatabaseFile + "-wal", Path.Combine(snapshot, "wal"));
        }

        Assert.True(new FileInfo(Path.Combine(snapshot, "wal")).Length > 0, "the scenario needs frames in the WAL");
        lib.CloseKeepingFiles(); // a clean close would checkpoint and delete the WAL; put the killed state back
        File.Copy(Path.Combine(snapshot, "db"), paths.DatabaseFile, overwrite: true);
        File.Copy(Path.Combine(snapshot, "wal"), paths.DatabaseFile + "-wal", overwrite: true);
        File.Delete(paths.DatabaseFile + "-shm");
        return (dir, new AppPathsSnapshot(paths, backup.Path, atBackup, current));
    }

    internal sealed record AppPathsSnapshot(ArchiveX.Infrastructure.Paths.AppPaths Paths, string BackupPath, string AtBackup, string Current);

    private static void CopyShared(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("committed")]
    public async Task An_io_error_after_the_restored_copy_is_in_place_keeps_the_restore_and_never_mixes_in_the_old_wal(string step)
    {
        var (dir, state) = await ArrangeAsync();
        using var cleanup = dir;
        var paths = state.Paths;

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(1), NullLogger.Instance, EmbeddedMigrations.All,
            new RestoreHooks { At = s => { if (s == step) { throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); } } })!;
        SqliteConnection.ClearAllPools();

        // The restored copy is the live database, so the restore happened and is reported as such.
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.False(outcome.KeepDatabaseClosed);

        // The previous database stays together in the preserved folder; nothing of it is next to the restored file.
        Assert.False(File.Exists(paths.DatabaseFile + "-wal"), "the previous database's WAL must not sit next to the restored database");
        Assert.False(File.Exists(paths.DatabaseFile + "-shm"));
        Assert.True(File.Exists(Path.Combine(outcome.PreservedDirectory!, "archivex.db")));
        Assert.True(File.Exists(Path.Combine(outcome.PreservedDirectory!, "archivex.db-wal")));

        Assert.Equal(state.AtBackup, BackupRestoreTests.Fingerprint(paths.DatabaseFile));
        Assert.Equal((true, 0L), BackupRestoreTests.Health(paths.DatabaseFile));

        // The next start has nothing left to resolve and opens the restored catalog.
        var next = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(2), NullLogger.Instance);
        Assert.True(next is null || next.Succeeded, next?.Message);
        Assert.False(File.Exists(DatabaseRestorer.JournalPath(paths)));
        using var reopened = await CreateAsync(dir, start: false);
        Assert.Equal(30, await reopened.Catalog.CountItemsAsync(new ArchiveX.Application.Catalog.ItemQuery(), Ct));
    }

    [Fact]
    public async Task A_failed_copy_is_rolled_back_with_the_previous_wal_and_leaves_no_partial_copy_behind()
    {
        var (dir, state) = await ArrangeAsync();
        using var cleanup = dir;
        var paths = state.Paths;

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(1), NullLogger.Instance, EmbeddedMigrations.All,
            new RestoreHooks { At = s => { if (s == "copied") { throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); } } })!;
        SqliteConnection.ClearAllPools();

        Assert.False(outcome.Succeeded);
        Assert.False(outcome.KeepDatabaseClosed);
        Assert.True(File.Exists(paths.DatabaseFile + "-wal")); // the previous database is back together with its own WAL
        Assert.False(File.Exists(paths.DatabaseFile + DatabaseRestorer.RestoringSuffix), "a failed restore must not leave a database-sized copy behind");
        Assert.Equal(state.Current, BackupRestoreTests.Fingerprint(paths.DatabaseFile));
        Assert.Equal((true, 0L), BackupRestoreTests.Health(paths.DatabaseFile));
    }
}
