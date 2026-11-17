using ArchiveX.Application.Activity;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Sources;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Infrastructure.Persistence.Migrations;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 10: catalog backups (staged, described, cancellable), restore drills on synthetic archives (preview, safety backup,
/// relationships preserved, comparison with storage), interrupted restores at every step, compatibility rules and retention.
/// </summary>
public class BackupRestoreTests
{
    /// <summary>Thrown by a hook to simulate the process being killed: not an I/O error, so no cleanup or rollback code runs.</summary>
    internal sealed class SimulatedKill : Exception
    {
        public SimulatedKill()
            : base("simulated process termination")
        {
        }
    }

    /// <summary>A realistic synthetic archive: referenced items, managed imports, tags, collections and a registered folder.</summary>
    internal static async Task<Guid[]> SeedAsync(TestLibrary lib, int referenced = 40, int imported = 6)
    {
        var ids = new List<Guid>();
        for (var i = 0; i < referenced; i++)
        {
            ids.Add((await lib.AddReferencedAsync($"belge-{i:D3}.txt", 100 + i, description: i % 3 == 0 ? "yıllık rapor " + i : null)).Id);
        }

        foreach (var (name, size, seed) in Enumerable.Range(0, imported).Select(i => ($"vault-{i}.bin", 20_000 + i * 997, 50 + i)))
        {
            var path = HybridFixture.WriteFile(lib.Directory.Combine("originals", name), size, seed);
            ids.Add((await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(path), null, Ct)).Item.Id);
        }

        var red = await lib.Tags.CreateAsync("kırmızı", "#FF0000", Ct);
        var work = await lib.Tags.CreateAsync("iş", null, Ct);
        await lib.Tags.AssignAsync(red.Id, ids.Take(10).ToArray(), Ct);
        await lib.Tags.AssignAsync(work.Id, ids.Skip(5).Take(20).ToArray(), Ct);
        var parent = await lib.Collections.CreateAsync("Arşiv", null, null, Ct);
        var child = await lib.Collections.CreateAsync("2025", parent.Id, null, Ct);
        await lib.Collections.AddItemsAsync(child.Id, ids.Skip(3).Take(12).ToArray(), Ct);
        return [.. ids];
    }

    /// <summary>Everything that identifies the catalog's content and relationships (independent of row order).</summary>
    internal static string Fingerprint(string databasePath)
    {
        using var c = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        c.Open();
        string Q(string sql)
        {
            using var command = c.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        }

        var result = string.Join("\n",
            Q("SELECT group_concat(id || ':' || display_name || ':' || coalesce(description, ''), '|') FROM (SELECT * FROM LibraryItems ORDER BY id)"),
            Q("SELECT group_concat(item_id || ':' || kind || ':' || coalesce(path_key, '') || coalesce(blob_hash, ''), '|') FROM (SELECT * FROM FileLocations ORDER BY id)"),
            Q("SELECT group_concat(hash, '|') FROM (SELECT hash FROM ManagedBlobs ORDER BY hash)"),
            Q("SELECT group_concat(tag_id || ':' || item_id, '|') FROM (SELECT * FROM ItemTags ORDER BY tag_id, item_id)"),
            Q("SELECT group_concat(collection_id || ':' || item_id, '|') FROM (SELECT * FROM CollectionItems ORDER BY collection_id, item_id)"),
            Q("SELECT group_concat(id || ':' || coalesce(parent_id, '') || ':' || name, '|') FROM (SELECT * FROM Collections ORDER BY id)"));
        c.Close();
        SqliteConnection.ClearAllPools();
        return result;
    }

    internal static (bool Integrity, long ForeignKeyViolations) Health(string databasePath)
    {
        using var c = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var integrity = c.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check";
        var ok = string.Equals((string)integrity.ExecuteScalar()!, "ok", StringComparison.Ordinal);
        using var fk = c.CreateCommand();
        fk.CommandText = "PRAGMA foreign_key_check";
        long violations = 0;
        using (var reader = fk.ExecuteReader())
        {
            while (reader.Read())
            {
                violations++;
            }
        }

        c.Close();
        SqliteConnection.ClearAllPools();
        return (ok, violations);
    }

    private static DatabaseHealthService Health(TestLibrary lib) => (DatabaseHealthService)lib.Get<IDatabaseHealth>();

    [Fact]
    public async Task A_backup_is_written_under_a_temporary_name_validated_published_and_described_by_a_manifest()
    {
        using var lib = await CreateAsync(start: false);
        await SeedAsync(lib, referenced: 10, imported: 2);
        var progress = new List<BackupProgress>();

        var backup = await lib.Get<IDatabaseHealth>().CreateVerifiedBackupAsync("manual", new SyncProgress<BackupProgress>(progress.Add), Ct);

        Assert.True(backup.IsRestorable, string.Join("; ", backup.Problems));
        Assert.True(File.Exists(backup.Path));
        Assert.Empty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory, "*.partial*"));
        Assert.Contains(progress, p => p.Stage == BackupStage.Copying && p.PagesDone == p.PagesTotal && p.PagesTotal > 0);
        var manifest = BackupStore.ReadManifest(backup.Path)!;
        Assert.Equal(BackupManifest.CatalogContent, manifest.Content);
        Assert.False(manifest.IncludesFileContent); // a catalog backup never claims to hold the user's files
        Assert.Equal(backup.Sha256, manifest.Sha256);
        Assert.Equal(new FileInfo(backup.Path).Length, manifest.SizeBytes);
        Assert.Equal(BackupOrigin.Manual, manifest.Origin);
        Assert.Equal(lib.Database.SchemaVersion, manifest.SchemaVersion);
        Assert.Equal(12, manifest.Items);
        Assert.Equal(2, manifest.Blobs);
        Assert.NotNull(manifest.VerifiedUtc);

        var listed = Assert.Single(lib.Get<IDatabaseHealth>().ListBackups());
        Assert.Equal(BackupRecordStatus.Verified, listed.Status);
        Assert.True(listed.IsLatestVerified);
    }

    [Fact]
    public async Task A_cancelled_backup_leaves_neither_a_backup_nor_a_partial_file()
    {
        using var lib = await CreateAsync(start: false);
        await SeedAsync(lib, referenced: 200, imported: 0);
        using var cts = new CancellationTokenSource();
        var health = Health(lib);
        health.BackupHooks = new BackupHooks { PagesPerStep = 1, AfterStep = pages => { if (pages >= 3) { cts.Cancel(); } } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => health.CreateVerifiedBackupAsync("manual", null, cts.Token));

        Assert.Empty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory));
        Assert.Empty(health.ListBackups());
        var activity = await lib.Get<IActivityLog>().QueryAsync(new ActivityQuery { Category = ActivityCategory.Database }, Ct);
        Assert.Contains(activity.Entries, e => e.Kind == "database.backup.cancelled" && e.Result == ActivityResult.Cancelled);
    }

    [Fact]
    public async Task A_full_drive_during_a_backup_leaves_no_backup_and_an_explained_failure()
    {
        using var lib = await CreateAsync(start: false);
        await SeedAsync(lib, referenced: 100, imported: 0);
        var health = Health(lib);
        var liveBefore = Fingerprint(lib.Paths.DatabaseFile);
        health.BackupHooks = new BackupHooks
        {
            PagesPerStep = 2,
            AfterStep = pages => { if (pages >= 4) { throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); } },
        };

        var ex = await Assert.ThrowsAnyAsync<IOException>(() => health.CreateVerifiedBackupAsync("manual", null, Ct));

        Assert.Contains("space", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(lib.Paths.DatabaseBackupsDirectory));
        Assert.Equal(liveBefore, Fingerprint(lib.Paths.DatabaseFile)); // the live catalog is untouched
        var activity = await lib.Get<IActivityLog>().QueryAsync(new ActivityQuery { Category = ActivityCategory.Database }, Ct);
        Assert.Contains(activity.Entries, e => e.Kind == "database.backup.failed" && e.Result == ActivityResult.Failed);
    }

    [Fact]
    public async Task A_partial_file_left_by_a_killed_backup_is_never_listed_and_is_removed_by_the_next_backup()
    {
        using var lib = await CreateAsync(start: false);
        await SeedAsync(lib, referenced: 5, imported: 0);
        Directory.CreateDirectory(lib.Paths.DatabaseBackupsDirectory);
        var leftover = Path.Combine(lib.Paths.DatabaseBackupsDirectory, "archivex-v5-manual-20261116T090000Z.db.partial");
        await File.WriteAllBytesAsync(leftover, new byte[8192], Ct); // what a process killed mid-copy leaves behind
        var health = lib.Get<IDatabaseHealth>();

        Assert.Empty(health.ListBackups());
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);

        Assert.True(backup.IsRestorable);
        Assert.False(File.Exists(leftover));
        Assert.Single(health.ListBackups());
    }

    [Fact]
    public async Task Validation_detects_a_backup_changed_after_it_was_created_and_incompatible_schemas_are_refused()
    {
        using var lib = await CreateAsync(start: false);
        await SeedAsync(lib, referenced: 20, imported: 0);
        var health = lib.Get<IDatabaseHealth>();
        var good = await health.CreateVerifiedBackupAsync("manual", Ct);
        lib.Clock.UtcNow = lib.Clock.UtcNow.AddMinutes(1);
        var other = await health.CreateVerifiedBackupAsync("manual", Ct);

        // Changed bytes (same size): the manifest no longer matches although SQLite may still read the file.
        using (var stream = new FileStream(good.Path, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length - 10;
            stream.WriteByte(0x5A);
        }

        var changed = await health.ValidateBackupAsync(good.Path, Ct);
        Assert.False(changed.IsRestorable);
        Assert.Contains(changed.Problems, p => p.Contains("no longer matches", StringComparison.Ordinal));
        Assert.Equal(BackupRecordStatus.Damaged, health.ListBackups().Single(b => b.Path == good.Path).Status);

        // A schema written by a newer ArchiveX: listed as newer, refused by validation and by scheduling.
        using (var c = new SqliteConnection($"Data Source={other.Path};Pooling=False"))
        {
            c.Open();
            using var command = c.CreateCommand();
            command.CommandText = "INSERT INTO schema_migrations (version, name, checksum, applied_utc) VALUES (99, 'future', 'x', 0)";
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var newer = await health.ValidateBackupAsync(other.Path, Ct);
        Assert.False(newer.IsRestorable);
        Assert.Contains(newer.Problems, p => p.Contains("newer ArchiveX", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => health.ScheduleRestoreAsync(newer, Ct));
        Assert.Null(health.GetScheduledRestore());
    }

    [Fact]
    public async Task Restore_drill_round_trip_preserves_catalog_relationships_and_reports_storage_state()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        var referencedRoot = dir.Combine("Referans");
        HybridFixture.WriteFile(Path.Combine(referencedRoot, "a.txt"), 500, 1);
        HybridFixture.WriteFile(Path.Combine(referencedRoot, "alt", "b.txt"), 700, 2);
        var source = await lib.Get<ISourceService>().RegisterAsync(referencedRoot, null, Ct);
        await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        await SeedAsync(lib);
        var health = lib.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        var atBackup = Fingerprint(lib.Paths.DatabaseFile);

        // Work after the backup: more items, a further import (its blob will be "unregistered" after the restore).
        await lib.AddReferencedAsync("after-backup.txt");
        await lib.ImportAsync(("late.bin", 30_000, 99));
        var beforeRestore = Fingerprint(lib.Paths.DatabaseFile);
        var preview = await health.PreviewRestoreAsync(backup.Path, Ct);
        Assert.True(preview.CanRestore);
        Assert.False(preview.WillMigrate);
        Assert.Contains("restore.fewer-items", preview.Notes);
        Assert.Contains("restore.vault-unregistered", preview.Notes);
        Assert.Equal(preview.Backup.Items + 2, preview.Current!.Items);

        var scheduled = await health.ScheduleRestoreAsync(preview.Backup, Ct);
        Assert.NotNull(scheduled.SafetyBackupFileName); // the state being replaced is itself restorable
        var safety = health.ListBackups().Single(b => b.FileName == scheduled.SafetyBackupFileName);
        Assert.Equal(BackupOrigin.BeforeRestore, safety.Origin);
        Assert.Equal(BackupRecordStatus.Verified, safety.Status);
        var referencedBefore = FileLinks.Fingerprint(referencedRoot);
        var vaultBefore = HybridFixture.Snapshot((await lib.VaultAsync()).Blobs);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(2), NullLogger.Instance)!;

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.False(File.Exists(DatabaseRestorer.JournalPath(paths)));
        Assert.Equal(atBackup, Fingerprint(paths.DatabaseFile));
        Assert.Equal(beforeRestore, Fingerprint(Path.Combine(outcome.PreservedDirectory!, "archivex.db")));
        using var restored = await CreateAsync(dir, start: false);
        Assert.Equal(DatabaseState.Ready, restored.Database.State);
        Assert.Equal((true, 0L), Health(paths.DatabaseFile));

        // Compare with storage: every blob of the restored catalog is present; nothing on disk was changed.
        var report = (await restored.Get<IDatabaseHealth>().VerifyRestoredCatalogAsync(Ct))!;
        Assert.True(report.DatabaseHealthy, string.Join("; ", report.DatabaseProblems));
        Assert.Equal(6, report.Blobs);
        Assert.Equal(0, report.BlobsMissing);
        Assert.False(report.HasUnrecoverableLoss);
        Assert.Equal(1, report.Sources);
        Assert.Equal(0, report.SourcesUnreachable);
        var recorded = restored.Get<IDatabaseHealth>().GetLastRestoreOutcome()!.Verification!;
        Assert.Equal((report.Blobs, report.BlobsMissing, report.Items, report.CheckedUtc), (recorded.Blobs, recorded.BlobsMissing, recorded.Items, recorded.CheckedUtc));
        Assert.Equal(referencedBefore, FileLinks.Fingerprint(referencedRoot));
        Assert.Equal(vaultBefore, HybridFixture.Snapshot((await restored.VaultAsync()).Blobs)); // the late blob stays, unregistered
    }

    [Fact]
    public async Task The_storage_report_tells_unrecoverable_vault_loss_from_folders_that_are_only_unreachable()
    {
        using var lib = await CreateAsync(start: false);
        var referencedRoot = lib.Directory.Combine("Referans");
        HybridFixture.WriteFile(Path.Combine(referencedRoot, "a.txt"), 500, 1);
        HybridFixture.WriteFile(Path.Combine(referencedRoot, "b.txt"), 600, 2);
        var source = await lib.Get<ISourceService>().RegisterAsync(referencedRoot, null, Ct);
        await lib.Get<IFolderScanner>().ScanAsync(source.Id, null, Ct);
        var hashes = await lib.ImportAsync(("x.bin", 10_000, 1), ("y.bin", 11_000, 2));
        var vault = await lib.VaultAsync();
        File.SetAttributes(vault.BlobPath(hashes[0]), FileAttributes.Normal);
        File.Delete(vault.BlobPath(hashes[0]));      // test-only: a vault file lost outside ArchiveX
        Directory.Move(referencedRoot, referencedRoot + "-unplugged"); // a drive that is not connected now

        var report = await lib.Get<IDatabaseHealth>().CheckCatalogAgainstStorageAsync(Ct);

        Assert.Equal(1, report.BlobsMissing);
        Assert.True(report.HasUnrecoverableLoss);
        Assert.Contains(hashes[0].Value, report.MissingBlobSample);
        Assert.Equal(1, report.SourcesUnreachable);
        Assert.Equal(2, report.ReferencedInUnreachableSources);
        Assert.Equal(4, (await lib.Catalog.QueryItemsAsync(new ItemQuery(), Ct)).Items.Count); // nothing was removed or marked
    }

    [Theory]
    [InlineData("preserved:archivex.db", false)]
    [InlineData("copied", false)]
    [InlineData("verified", false)]
    [InlineData("renamed", true)]
    [InlineData("committed", true)]
    public async Task A_restore_killed_at_any_step_is_finished_or_rolled_back_at_the_next_start_and_never_leaves_an_empty_library(string step, bool rollsForward)
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        await SeedAsync(lib, referenced: 30, imported: 2);
        var health = lib.Get<IDatabaseHealth>();
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);
        var atBackup = Fingerprint(lib.Paths.DatabaseFile);
        await lib.AddReferencedAsync("newer-1.txt");
        await lib.AddReferencedAsync("newer-2.txt");
        var current = Fingerprint(lib.Paths.DatabaseFile);
        await health.ScheduleRestoreAsync(backup, Ct);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();

        Assert.Throws<SimulatedKill>(() => DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(1), NullLogger.Instance, EmbeddedMigrations.All,
            new RestoreHooks { At = s => { if (s == step) { throw new SimulatedKill(); } } }));
        SqliteConnection.ClearAllPools();
        Assert.True(File.Exists(DatabaseRestorer.JournalPath(paths)), "the journal survives the kill");

        // Next start.
        var resolved = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(2), NullLogger.Instance)!;

        Assert.True(resolved.ResumedAfterInterruption);
        Assert.False(resolved.KeepDatabaseClosed);
        Assert.Equal(rollsForward, resolved.Succeeded);
        Assert.False(File.Exists(DatabaseRestorer.JournalPath(paths)));
        Assert.False(File.Exists(paths.DatabaseFile + DatabaseRestorer.RestoringSuffix));
        Assert.Equal(rollsForward ? atBackup : current, Fingerprint(paths.DatabaseFile));
        Assert.Equal((true, 0L), Health(paths.DatabaseFile));
        Assert.True(File.Exists(backup.Path)); // the backup itself is never moved or changed

        // Recovery is idempotent: a further start finds nothing to do and the state stays the same.
        Assert.Null(DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(3), NullLogger.Instance));
        using var reopened = await CreateAsync(dir, start: false);
        Assert.Equal(rollsForward ? 32 : 34, await reopened.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }

    [Fact]
    public async Task A_restored_copy_that_does_not_verify_after_a_kill_is_set_aside_and_the_original_goes_back()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        await SeedAsync(lib, referenced: 30, imported: 0);
        var health = lib.Get<IDatabaseHealth>();
        await health.ScheduleRestoreAsync(await health.CreateVerifiedBackupAsync("manual", Ct), Ct);
        await lib.AddReferencedAsync("newer.txt");
        var current = Fingerprint(lib.Paths.DatabaseFile);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        Assert.Throws<SimulatedKill>(() => DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(1), NullLogger.Instance, EmbeddedMigrations.All,
            new RestoreHooks { At = s => { if (s == "renamed") { throw new SimulatedKill(); } } }));
        SqliteConnection.ClearAllPools();
        using (var stream = new FileStream(paths.DatabaseFile, FileMode.Open, FileAccess.Write))
        {
            stream.SetLength(4096); // the renamed copy was damaged (e.g. by the same failure that killed the process)
        }

        var resolved = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start.AddHours(2), NullLogger.Instance)!;

        Assert.False(resolved.Succeeded);
        Assert.Equal(current, Fingerprint(paths.DatabaseFile));
        Assert.True(File.Exists(Path.Combine(resolved.PreservedDirectory!, "failed-restore-archivex.db"))); // kept, not deleted
    }

    [Fact]
    public async Task An_untrustworthy_restore_journal_is_never_acted_upon_and_a_missing_database_is_not_replaced_by_an_empty_one()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        await lib.AddReferencedAsync("a.txt");
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        var outside = dir.Combine("outside");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "archivex.db"), "not mine", Ct);
        var journal = DatabaseRestorer.JournalPath(paths);
        await File.WriteAllTextAsync(journal, """{"backupFileName":"x.db","backupSha256":"00","preservedName":"..\\..\\..\\outside","phase":"Preserving","startedUtc":"2026-11-16T09:00:00+00:00"}""", Ct);
        var live = Fingerprint(paths.DatabaseFile);

        var withDatabase = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)!;

        Assert.False(withDatabase.Succeeded);
        Assert.False(withDatabase.KeepDatabaseClosed); // the live database is there and is used
        Assert.Equal(live, Fingerprint(paths.DatabaseFile));
        Assert.Equal("not mine", await File.ReadAllTextAsync(Path.Combine(outside, "archivex.db"), Ct));

        // Same untrusted record, but the library database is missing: keep the library closed rather than create an empty one.
        await File.WriteAllTextAsync(journal, "{ damaged", Ct);
        File.Move(paths.DatabaseFile, paths.DatabaseFile + ".elsewhere");
        var withoutDatabase = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)!;
        Assert.True(withoutDatabase.KeepDatabaseClosed);
        Assert.False(File.Exists(paths.DatabaseFile));
        Assert.True(File.Exists(journal)); // stays until the situation is resolved
    }

    [Fact]
    public async Task A_restore_is_refused_at_start_up_when_this_build_cannot_open_the_backup_schema()
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();
        await health.ScheduleRestoreAsync(await health.CreateVerifiedBackupAsync("manual", Ct), Ct);
        var paths = lib.Paths;
        lib.CloseKeepingFiles();
        var live = DatabaseHealthService.Sha256Of(paths.DatabaseFile);

        // An older ArchiveX (one migration less) was installed between scheduling and restarting.
        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance, EmbeddedMigrations.All.Take(EmbeddedMigrations.All.Count - 1).ToArray(), null)!;

        Assert.False(outcome.Succeeded);
        Assert.Contains("newer ArchiveX", outcome.Message, StringComparison.Ordinal);
        Assert.Equal(live, DatabaseHealthService.Sha256Of(paths.DatabaseFile));
        Assert.Null(DatabaseRestorer.ReadMarker(paths)); // never loops
    }

    [Fact]
    public async Task A_backup_from_before_a_migration_restores_and_is_migrated_after_a_new_backup()
    {
        using var dir = new TestDirectory();
        var paths = new Infrastructure.Paths.AppPaths(dir.Combine("appdata"));
        paths.EnsureDirectories();

        // A schema-4 library, as an older ArchiveX wrote it.
        var factory = new SqliteConnectionFactory(paths);
        var runner = new MigrationRunner(factory, paths, new FakeClock(TestLibrary.Start), NullLogger<MigrationRunner>.Instance);
        runner.Run(EmbeddedMigrations.All.Take(4).ToArray());

        SqliteConnection.ClearAllPools();
        using var lib = await CreateAsync(dir, start: false); // migrates to the current schema, backing up first
        var preMigration = lib.Get<IDatabaseHealth>().ListBackups().Single(b => b.Origin == BackupOrigin.BeforeMigration);
        Assert.Equal(BackupRecordStatus.NotVerified, preMigration.Status); // described, not yet validated

        var preview = await lib.Get<IDatabaseHealth>().PreviewRestoreAsync(preMigration.Path, Ct);

        Assert.True(preview.CanRestore, string.Join("; ", preview.Backup.Problems));
        Assert.True(preview.WillMigrate);
        Assert.Contains("restore.older-schema", preview.Notes);
        Assert.Equal(BackupRecordStatus.Verified, lib.Get<IDatabaseHealth>().ListBackups().Single(b => b.Path == preMigration.Path).Status);
    }

    [Fact]
    public async Task Retention_is_off_by_default_and_never_removes_the_newest_verified_backup_or_backups_it_did_not_write()
    {
        using var lib = await CreateAsync(start: false);
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();
        var created = new List<BackupValidation>();
        for (var i = 0; i < 5; i++)
        {
            lib.Clock.UtcNow = lib.Clock.UtcNow.AddHours(1);
            created.Add(await health.CreateVerifiedBackupAsync("manual", Ct));
        }

        var userCopy = Path.Combine(lib.Paths.DatabaseBackupsDirectory, "my-own-copy.db");
        File.Copy(created[0].Path, userCopy); // placed by the user: no manifest

        Assert.False(health.GetRetentionPolicy().IsEnabled);
        Assert.Empty((await health.PlanRetentionAsync(Ct)).ToDelete);

        await health.SetRetentionPolicyAsync(new BackupRetentionPolicy(2), Ct);
        var plan = await health.PlanRetentionAsync(Ct);

        Assert.Equal(Path.GetFileName(created[4].Path), plan.ProtectedFileName);
        Assert.Equal(created.Take(3).Select(b => Path.GetFileName(b.Path)).Order(), plan.ToDelete.Select(b => b.FileName).Order());
        Assert.Contains(plan.Kept, k => k.Backup.FileName == "my-own-copy.db" && k.Reason == "retention.not-archivex");
        Assert.All(created.Select(c => c.Path), p => Assert.True(File.Exists(p))); // planning deletes nothing

        var result = await health.ApplyRetentionAsync(plan, Ct);

        Assert.Equal(3, result.Deleted);
        Assert.Empty(result.Failed);
        Assert.Equal(
            new[] { Path.GetFileName(created[4].Path), Path.GetFileName(created[3].Path), "my-own-copy.db" }.Order(StringComparer.Ordinal),
            health.ListBackups().Select(b => b.FileName).Order(StringComparer.Ordinal));
        Assert.All(created.Take(3), b => Assert.False(File.Exists(b.Path + BackupStore.ManifestSuffix)));
        Assert.True(File.Exists(userCopy));
    }

    [Fact]
    public async Task Retention_deletes_nothing_when_the_protected_backup_no_longer_validates()
    {
        using var lib = await CreateAsync(start: false);
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();
        var created = new List<BackupValidation>();
        for (var i = 0; i < 3; i++)
        {
            lib.Clock.UtcNow = lib.Clock.UtcNow.AddHours(1);
            created.Add(await health.CreateVerifiedBackupAsync("manual", Ct));
        }

        await health.SetRetentionPolicyAsync(new BackupRetentionPolicy(1), Ct);
        var plan = await health.PlanRetentionAsync(Ct);
        Assert.Equal(2, plan.ToDelete.Count);
        using (var stream = new FileStream(created[2].Path, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length / 2;
            var b = stream.ReadByte();
            stream.Position = stream.Length / 2;
            stream.WriteByte((byte)(b ^ 0xFF)); // the last known-good backup was damaged after planning
        }

        var result = await health.ApplyRetentionAsync(plan, Ct);

        Assert.Equal(0, result.Deleted);
        Assert.All(created, b => Assert.True(File.Exists(b.Path)));
    }

    [Fact]
    public async Task Retention_with_no_verified_backup_proposes_nothing()
    {
        var backups = new[]
        {
            new BackupInfo(@"C:\x\a.db", "a.db", 10, TestLibrary.Start) { Manifest = new BackupManifest { FileName = "a.db", Origin = BackupOrigin.BeforeMigration, CreatedUtc = TestLibrary.Start }, Origin = BackupOrigin.BeforeMigration },
            new BackupInfo(@"C:\x\b.db", "b.db", 10, TestLibrary.Start.AddDays(1)) { Manifest = new BackupManifest { FileName = "b.db", Origin = BackupOrigin.Manual, CreatedUtc = TestLibrary.Start.AddDays(1) }, Origin = BackupOrigin.Manual },
        };

        var plan = BackupStore.Plan(backups, new BackupRetentionPolicy(1), null);

        Assert.Empty(plan.ToDelete);
        Assert.All(plan.Kept, k => Assert.Equal("retention.no-verified", k.Reason));
        await Task.CompletedTask;
    }
}

/// <summary>Synchronous <see cref="IProgress{T}"/> (Progress&lt;T&gt; posts to the thread pool and would race the assertions).</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
