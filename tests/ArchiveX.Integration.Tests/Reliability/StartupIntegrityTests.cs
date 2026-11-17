using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 10: corruption detection before the database is opened for writing. A damaged database is detected at start-up, left
/// byte-for-byte untouched, and a restore from a verified backup is offered (and works) — or the user explicitly keeps using it.
/// </summary>
public class StartupIntegrityTests
{
    private static async Task<(TestDirectory Dir, Infrastructure.Paths.AppPaths Paths, BackupValidation Backup)> LibraryWithBackupAsync(int items = 300)
    {
        var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        for (var i = 0; i < items; i++)
        {
            await lib.AddReferencedAsync($"file-{i}.txt", description: new string('x', 300));
        }

        var backup = await lib.Get<IDatabaseHealth>().CreateVerifiedBackupAsync("manual", Ct);
        using (var c = lib.Connections.Open())
        using (var command = c.CreateCommand())
        {
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            command.ExecuteNonQuery();
        }

        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        return (dir, paths, backup);
    }

    private static void DamagePages(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var garbage = new byte[16 * 1024];
        new Random(13).NextBytes(garbage);
        stream.Position = stream.Length / 2; // page 1 (the header) stays intact: only a deep check can tell
        stream.Write(garbage);
    }

    [Fact]
    public async Task A_damaged_database_is_detected_at_start_up_left_untouched_and_restored_from_a_verified_backup()
    {
        var (dir, paths, backup) = await LibraryWithBackupAsync();
        using var _ = dir;
        DamagePages(paths.DatabaseFile);
        var damagedHash = DatabaseHealthService.Sha256Of(paths.DatabaseFile);

        // The previous session did not close cleanly (no clean shutdown recorded), so the start-up probe runs quick_check.
        var damaged = await TestLibrary.OpenAsync(dir, s => s.AddArchiveXStorageForTests());
        {
            Assert.True(damaged.Database.PreviousSessionEndedUnexpectedly);
            Assert.Equal(DatabaseState.Failed, damaged.Database.State);
            Assert.Equal(DatabaseFailureKind.Damaged, damaged.Database.FailureKind);
            Assert.Contains("Recovery", damaged.Database.FailureReason, StringComparison.Ordinal);
            var health = damaged.Get<IDatabaseHealth>();
            var record = health.GetDamageRecord();
            Assert.NotNull(record);
            Assert.Equal("startup", record.Source);

            // Offered: the newest verified backup. Scheduling works although the current database is closed (no safety backup).
            var offered = health.ListBackups().Single(b => b.IsLatestVerified);
            Assert.Equal(backup.Path, offered.Path);
            var preview = await health.PreviewRestoreAsync(offered.Path, Ct);
            Assert.True(preview.CanRestore);
            Assert.Contains("restore.current-unavailable", preview.Notes);
            var scheduled = await health.ScheduleRestoreAsync(preview.Backup, Ct);
            Assert.Null(scheduled.SafetyBackupFileName);
            damaged.CloseKeepingFiles();
        }

        Assert.Equal(damagedHash, DatabaseHealthService.Sha256Of(paths.DatabaseFile)); // never written to
        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddDays(1), NullLogger.Instance)!;
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(damagedHash, DatabaseHealthService.Sha256Of(Path.Combine(outcome.PreservedDirectory!, "archivex.db"))); // kept for forensics

        using var restored = await TestLibrary.OpenAsync(dir);
        Assert.Equal(DatabaseState.Ready, restored.Database.State);
        Assert.Null(restored.Get<IDatabaseHealth>().GetDamageRecord());
        Assert.Equal(300, await restored.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task After_a_clean_shutdown_only_the_cheap_probe_runs_so_hidden_damage_is_left_to_the_routine_check()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync(items: 50);
        using var _d = dir;
        var lib = await TestLibrary.OpenAsync(dir);
        {
            Assert.Equal(DatabaseState.Ready, lib.Database.State);
            lib.Database.MarkSessionClosed();
            lib.CloseKeepingFiles();
        }

        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(paths.DatabaseFile)!, "session.json")));
        using var reopened = await TestLibrary.OpenAsync(dir);
        Assert.Equal(DatabaseState.Ready, reopened.Database.State);
        Assert.False(reopened.Database.PreviousSessionEndedUnexpectedly);
    }

    [Fact]
    public async Task Damage_found_by_a_routine_check_is_not_written_into_the_database_and_is_confirmed_before_the_next_open()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync();
        using var _d = dir;
        var lib = await TestLibrary.OpenAsync(dir);
        {
            lib.Database.MarkSessionClosed(); // a clean session: the start-up probe would not run quick_check by itself
            lib.CloseKeepingFiles();
        }

        DamagePages(paths.DatabaseFile);
        var running = await TestLibrary.OpenAsync(dir);
        {
            Assert.Equal(DatabaseState.Ready, running.Database.State); // hidden damage: the cheap probe cannot see it
            var checksBefore = Count(running, "SELECT count(*) FROM IntegrityChecks");
            var report = await running.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Quick, null, Ct);
            Assert.True(report.IndicatesPhysicalDamage);
            Assert.Equal(checksBefore, Count(running, "SELECT count(*) FROM IntegrityChecks")); // nothing written to the damaged file
            Assert.Equal("check", running.Get<IDatabaseHealth>().GetDamageRecord()!.Source);
            running.Database.MarkSessionClosed();
            running.CloseKeepingFiles();
        }

        var hash = DatabaseHealthService.Sha256Of(paths.DatabaseFile);
        using var next = await TestLibrary.OpenAsync(dir);
        Assert.Equal(DatabaseFailureKind.Damaged, next.Database.FailureKind);
        Assert.Equal(hash, DatabaseHealthService.Sha256Of(paths.DatabaseFile));
    }

    [Fact]
    public async Task A_damage_record_that_is_not_confirmed_is_cleared_and_the_library_opens()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync(items: 20);
        using var _d = dir;
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DatabaseFile)!);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(paths.DatabaseFile)!, "database-health.json"),
            """{"detectedUtc":"2026-11-16T09:00:00+00:00","source":"check","level":"Full","findings":["integrity_check: transient read error"]}""", Ct);

        using var lib = await TestLibrary.OpenAsync(dir);

        Assert.Equal(DatabaseState.Ready, lib.Database.State);
        Assert.Null(lib.Get<IDatabaseHealth>().GetDamageRecord());
    }

    [Fact]
    public async Task The_user_can_keep_using_a_damaged_database_after_a_copy_of_it_was_preserved()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync();
        using var _d = dir;
        DamagePages(paths.DatabaseFile);
        string preserved;
        var damaged = await TestLibrary.OpenAsync(dir);
        {
            Assert.Equal(DatabaseFailureKind.Damaged, damaged.Database.FailureKind);
            preserved = await damaged.Get<IDatabaseHealth>().AcceptDamagedDatabaseAsync(Ct);
            damaged.CloseKeepingFiles();
        }

        Assert.Equal(DatabaseHealthService.Sha256Of(paths.DatabaseFile), DatabaseHealthService.Sha256Of(Path.Combine(preserved, "archivex.db")));
        using var accepted = await TestLibrary.OpenAsync(dir);
        Assert.Equal(DatabaseState.Ready, accepted.Database.State); // the user's decision; checks keep reporting the damage
        Assert.NotNull(accepted.Get<IDatabaseHealth>().GetDamageRecord()!.AcceptedUtc);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("not-sqlite")]
    [InlineData("zeroed-header")]
    public async Task Structurally_damaged_files_are_detected_even_after_a_clean_shutdown(string damage)
    {
        var (dir, paths, _) = await LibraryWithBackupAsync(items: 100);
        using var _d = dir;
        var lib = await TestLibrary.OpenAsync(dir);
        {
            lib.Database.MarkSessionClosed();
            lib.CloseKeepingFiles();
        }

        switch (damage)
        {
            case "truncated":
                using (var s = new FileStream(paths.DatabaseFile, FileMode.Open, FileAccess.Write))
                {
                    s.SetLength(s.Length / 3);
                }

                break;
            case "not-sqlite":
                await File.WriteAllTextAsync(paths.DatabaseFile, "this is a text file now", Ct);
                break;
            default:
                using (var s = new FileStream(paths.DatabaseFile, FileMode.Open, FileAccess.Write))
                {
                    s.Write(new byte[100]);
                }

                break;
        }

        var hash = DatabaseHealthService.Sha256Of(paths.DatabaseFile);
        using var opened = await TestLibrary.OpenAsync(dir);

        Assert.Equal(DatabaseState.Failed, opened.Database.State);
        Assert.Equal(DatabaseFailureKind.Damaged, opened.Database.FailureKind);
        Assert.Equal(hash, DatabaseHealthService.Sha256Of(paths.DatabaseFile));
        Assert.Contains(opened.Get<IDatabaseHealth>().ListBackups(), b => b.IsLatestVerified);
    }

    [Fact]
    public async Task A_garbage_write_ahead_log_left_by_a_crash_does_not_damage_the_committed_catalog()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync(items: 40);
        using var _d = dir;
        // A crash left a -wal file whose frames are garbage (torn write): SQLite verifies frame checksums and ignores them.
        var garbage = new byte[64 * 1024];
        new Random(7).NextBytes(garbage);
        await File.WriteAllBytesAsync(paths.DatabaseFile + "-wal", garbage, Ct);

        using var lib = await TestLibrary.OpenAsync(dir);

        Assert.Equal(DatabaseState.Ready, lib.Database.State);
        Assert.Equal(40, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        var report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    [Fact]
    public async Task A_library_that_cannot_be_read_is_a_storage_failure_not_damage()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync(items: 5);
        using var _d = dir;
        using var locker = new FileStream(paths.DatabaseFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None); // another program holds it

        using var lib = await TestLibrary.OpenAsync(dir);

        Assert.Equal(DatabaseState.Failed, lib.Database.State);
        Assert.Equal(DatabaseFailureKind.Storage, lib.Database.FailureKind);
        Assert.Null(lib.Get<IDatabaseHealth>().GetDamageRecord()); // never recorded as damage
    }

    [Fact]
    public async Task A_database_held_for_a_moment_after_a_crash_is_opened_after_a_short_retry()
    {
        var (dir, paths, _) = await LibraryWithBackupAsync(items: 5);
        using var _d = dir;
        var locker = new FileStream(paths.DatabaseFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None); // e.g. antivirus, a dying process
        var release = Task.Run(async () =>
        {
            await Task.Delay(400, Ct);
            await locker.DisposeAsync();
        }, Ct);

        using var lib = await TestLibrary.OpenAsync(dir);
        await release;

        Assert.Equal(DatabaseState.Ready, lib.Database.State);
        Assert.Equal(5, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    private static long Count(TestLibrary lib, string sql)
    {
        using var c = lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }
}

internal static class StartupTestServices
{
    /// <summary>The storage layer (vault location for restore checks) without starting jobs.</summary>
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddArchiveXStorageForTests(this Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
        Storage.DependencyInjection.AddArchiveXStorage(services);
}
