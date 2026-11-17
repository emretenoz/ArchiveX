using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Application.Integrity;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Domain.Integrity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

public class DatabaseHealthTests
{
    private static void Exec(TestLibrary lib, string sql, bool foreignKeys = true)
    {
        using var c = lib.Connections.Open();
        using var command = c.CreateCommand();
        command.CommandText = (foreignKeys ? string.Empty : "PRAGMA foreign_keys = OFF; ") + sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_healthy_database_passes_quick_and_full_checks_and_results_are_recorded()
    {
        using var lib = await CreateAsync();
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();

        var quick = await health.CheckAsync(DatabaseCheckLevel.Quick, null, Ct);
        var full = await health.CheckAsync(DatabaseCheckLevel.Full, null, Ct);

        Assert.Equal(HealthStatus.Healthy, quick.Status);
        Assert.Equal(HealthStatus.Healthy, full.Status);
        Assert.Empty(full.Findings);
        Assert.Equal(quick.SupportedSchemaVersion, quick.SchemaVersion);
        Assert.True(quick.DatabaseBytes > 0);
        Assert.Equal(HealthStatus.Healthy, (await health.GetLastReportAsync(DatabaseCheckLevel.Full, Ct))!.Status);
        var activity = await lib.Get<IActivityLog>().QueryAsync(new ActivityQuery { Category = ActivityCategory.Database }, Ct);
        Assert.Equal(2, activity.Entries.Count);
    }

    [Fact]
    public async Task Foreign_key_violations_are_reported()
    {
        using var lib = await CreateAsync();
        Exec(lib, """
            INSERT INTO FileLocations (id, item_id, kind, path, path_key, added_utc) VALUES ('00000000-0000-0000-0000-0000000000aa', 'no-such-item', 2, 'C:\x', 'c:\x', 0)
            """, foreignKeys: false);

        var report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Quick, null, Ct);

        Assert.Equal(HealthStatus.Error, report.Status);
        Assert.Contains(report.Findings, f => f.Check == "foreign_key_check" && f.Message.Contains("FileLocations", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_tampered_migration_history_is_reported()
    {
        using var lib = await CreateAsync();
        Exec(lib, "UPDATE schema_migrations SET checksum = 'tampered' WHERE version = 2");

        var report = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Quick, null, Ct);

        Assert.Equal(HealthStatus.Error, report.Status);
        Assert.Contains(report.Findings, f => f.Check == "migrations" && f.Message.Contains("migration 2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_damaged_search_index_is_a_warning_and_the_rebuild_job_repairs_it_after_a_backup()
    {
        using var lib = await CreateAsync();
        await lib.AddReferencedAsync("rapor.pdf");
        Exec(lib, "DELETE FROM IndexDocuments");

        var before = await lib.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);
        Assert.Equal(HealthStatus.Warning, before.Status);
        Assert.Contains(before.Findings, f => f.Check == "search_index");

        var job = await lib.RunAsync(JobRequests.RebuildSearchIndex());

        Assert.Equal(JobState.Completed, job.State);
        Assert.Equal(HealthStatus.Healthy, (await lib.Get<IDatabaseHealth>().GetLastReportAsync(DatabaseCheckLevel.Full, Ct))!.Status);
        Assert.NotEmpty(lib.Get<IDatabaseHealth>().ListBackups()); // the database was preserved before the repair
    }

    [Fact]
    public async Task A_corrupted_database_file_is_detected_without_crashing()
    {
        using var lib = await CreateAsync(start: false);
        for (var i = 0; i < 300; i++)
        {
            await lib.AddReferencedAsync($"file-{i}.txt", description: new string('x', 300));
        }

        Exec(lib, "PRAGMA wal_checkpoint(TRUNCATE)");
        lib.CloseKeepingFiles();
        var path = lib.Paths.DatabaseFile;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            // Overwrite pages in the middle of the file (page 1, the header, stays intact).
            var garbage = new byte[16 * 1024];
            new Random(13).NextBytes(garbage);
            stream.Position = stream.Length / 2;
            stream.Write(garbage);
        }

        // Phase 10: the previous session did not close cleanly (no clean shutdown was recorded), so the start-up probe runs
        // quick_check before anything opens the database for writing: the damage is detected and the file is left alone.
        var before = DatabaseHealthService.Sha256Of(path);
        using var reopened = await TestLibrary.OpenAsync(lib.Directory, s => { });
        Assert.Equal(DatabaseState.Failed, reopened.Database.State);
        Assert.Equal(DatabaseFailureKind.Damaged, reopened.Database.FailureKind);
        Assert.Equal(before, DatabaseHealthService.Sha256Of(path));

        // The checks still work on the damaged file (read-only) and report it.
        var report = await reopened.Get<IDatabaseHealth>().CheckAsync(DatabaseCheckLevel.Full, null, Ct);

        Assert.Equal(HealthStatus.Error, report.Status);
        Assert.NotEmpty(report.Findings);
        Assert.True(report.IndicatesPhysicalDamage);
        Assert.Equal(before, DatabaseHealthService.Sha256Of(path));
    }

    [Fact]
    public async Task Verified_backups_are_restorable_and_damaged_ones_are_not()
    {
        using var lib = await CreateAsync();
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();

        var good = await health.CreateVerifiedBackupAsync("manual", Ct);
        Assert.True(good.IsRestorable, string.Join("; ", good.Problems));
        Assert.Equal(1, good.Items);
        Assert.True(File.Exists(good.Path));
        Assert.False(File.Exists(good.Path + "-wal")); // a backup is a single self-contained file

        var second = await health.CreateVerifiedBackupAsync("manual", Ct);
        Assert.NotEqual(good.Path, second.Path); // never overwrites

        var damaged = Path.Combine(lib.Paths.DatabaseBackupsDirectory, "damaged.db");
        File.Copy(good.Path, damaged);
        using (var stream = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = 4096 + 100;
            stream.Write(new byte[8192]);
        }

        var notSqlite = Path.Combine(lib.Paths.DatabaseBackupsDirectory, "notes.db");
        await File.WriteAllTextAsync(notSqlite, "this is not a database", Ct);
        var foreign = Path.Combine(lib.Paths.DatabaseBackupsDirectory, "foreign.db");
        using (var c = new SqliteConnection($"Data Source={foreign};Pooling=False"))
        {
            c.Open();
            using var command = c.CreateCommand();
            command.CommandText = "CREATE TABLE t (x INTEGER)";
            command.ExecuteNonQuery();
        }

        Assert.False((await health.ValidateBackupAsync(damaged, Ct)).IsRestorable);
        Assert.False((await health.ValidateBackupAsync(notSqlite, Ct)).IsRestorable);
        var foreignResult = await health.ValidateBackupAsync(foreign, Ct);
        Assert.False(foreignResult.IsRestorable);
        Assert.Contains(foreignResult.Problems, p => p.Contains("migration history", StringComparison.OrdinalIgnoreCase));
        await Assert.ThrowsAsync<InvalidOperationException>(() => health.ScheduleRestoreAsync(foreignResult, Ct));
    }

    [Fact]
    public async Task A_confirmed_restore_is_applied_at_the_next_start_and_preserves_the_current_database()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false); // no scheduler: nothing may hold the database open at "restart"
        await lib.AddReferencedAsync("before.txt");
        var health = lib.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        await lib.AddReferencedAsync("after-backup.txt");
        var scheduled = await health.ScheduleRestoreAsync(backup, Ct);
        Assert.Equal(backup.Path, scheduled.BackupPath);
        Assert.Equal(2, (await lib.Catalog.QueryItemsAsync(new Application.Catalog.ItemQuery(), Ct)).Items.Count); // nothing changed yet
        var paths = lib.Paths;
        lib.CloseKeepingFiles();

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(1), NullLogger.Instance);

        Assert.NotNull(outcome);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(File.Exists(Path.Combine(outcome.PreservedDirectory!, "archivex.db")));
        Assert.True(File.Exists(backup.Path)); // the backup itself is copied, not moved
        using var restored = await CreateAsync(dir);
        var items = (await restored.Catalog.QueryItemsAsync(new Application.Catalog.ItemQuery(), Ct)).Items;
        Assert.Equal(["before.txt"], items.Select(i => i.DisplayName));
        Assert.Null(restored.Get<IDatabaseHealth>().GetScheduledRestore());
        Assert.True(restored.Get<IDatabaseHealth>().GetLastRestoreOutcome()!.Succeeded);

        // The preserved database is intact and still holds the newer state.
        using var preserved = new SqliteConnection($"Data Source={Path.Combine(outcome.PreservedDirectory!, "archivex.db")};Mode=ReadOnly;Pooling=False");
        preserved.Open();
        using var command = preserved.CreateCommand();
        command.CommandText = "SELECT count(*) FROM LibraryItems";
        Assert.Equal(2L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public async Task A_restore_is_refused_when_the_backup_changed_after_validation()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false); // no scheduler: nothing may hold the database open at "restart"
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        await health.ScheduleRestoreAsync(backup, Ct);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        await File.AppendAllTextAsync(backup.Path, "tampered", Ct);
        var liveBefore = DatabaseHealthService.Sha256Of(paths.DatabaseFile);

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)!;

        Assert.False(outcome.Succeeded);
        Assert.Contains("changed", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(liveBefore, DatabaseHealthService.Sha256Of(paths.DatabaseFile)); // live database untouched
        Assert.Null(DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)); // never loops
    }

    [Fact]
    public async Task Integrity_overview_never_reports_unchecked_data_as_healthy()
    {
        using var lib = await CreateAsync();
        var overview = lib.Get<IntegrityOverviewService>();

        var empty = await overview.GetAsync(Ct);
        Assert.Equal(HealthStatus.NotChecked, empty.DatabaseHealth);
        Assert.Equal(HealthStatus.NotChecked, empty.StorageHealth);
        Assert.Contains(empty.Recommendations, r => r.Code == "db.run-check");

        await lib.ImportAsync(("a.bin", 1000, 1));
        var unverified = await overview.GetAsync(Ct);
        Assert.Equal(HealthStatus.NotChecked, unverified.StorageHealth);
        Assert.Contains(unverified.Recommendations, r => r.Code == "storage.verify");

        await lib.RunAsync(JobRequests.VerifyVault(JobPriority.User, incremental: false));
        await lib.RunAsync(JobRequests.CheckDatabase(JobPriority.User, DatabaseCheckLevel.Quick));
        var checkedOverview = await overview.GetAsync(Ct);
        Assert.Equal(HealthStatus.Healthy, checkedOverview.StorageHealth);
        Assert.Equal(HealthStatus.Healthy, checkedOverview.DatabaseHealth);
        Assert.NotNull(checkedOverview.LastCompletedVaultScanUtc);
        Assert.Equal(1, checkedOverview.Blobs.Verified);
    }

    [Fact]
    public async Task Maintenance_is_planned_once_at_maintenance_priority()
    {
        using var lib = await CreateAsync(start: false);
        await lib.ImportAsync(("a.bin", 1000, 1));
        var planner = lib.Get<MaintenancePlanner>();

        Assert.Equal(3, await planner.PlanAsync(Ct));
        Assert.Equal(0, await planner.PlanAsync(Ct)); // deduplicated while queued
        var jobs = await lib.Get<IJobStore>().ListAsync(new JobListQuery(), Ct);
        Assert.Equal(3, jobs.Count);
        Assert.All(jobs, j => Assert.Equal(JobPriority.Maintenance, j.Priority));
        Assert.Contains(jobs, j => j.Kind == JobKind.BlobVerification && j.PayloadJson!.Contains("\"incremental\":true", StringComparison.Ordinal));
    }
}
