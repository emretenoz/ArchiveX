using ArchiveX.Application.Diagnostics;
using ArchiveX.Application.Persistence;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Security;

/// <summary>
/// Phase 10 × Phase 9: recovery does not bypass the filesystem rules. Backups are never listed, written, restored or deleted
/// through a link; recovery records are not trusted; retention and partial cleanup delete only names of their own form inside the
/// backups folder; recovery diagnostics stay redacted.
/// </summary>
public class RecoverySecurityTests
{
    [Fact]
    public async Task A_backups_folder_replaced_by_a_junction_is_never_read_written_restored_or_cleaned_through()
    {
        using var lib = await CreateAsync(start: false);
        await lib.AddReferencedAsync("a.txt");
        var health = lib.Get<IDatabaseHealth>();
        var good = await health.CreateVerifiedBackupAsync("manual", Ct);
        var outside = lib.Directory.Combine("elsewhere");
        Directory.CreateDirectory(outside);
        File.Copy(good.Path, Path.Combine(outside, Path.GetFileName(good.Path)));
        File.Copy(good.Path + BackupStore.ManifestSuffix, Path.Combine(outside, Path.GetFileName(good.Path) + BackupStore.ManifestSuffix));
        var before = FileLinks.Fingerprint(outside);
        Directory.Move(lib.Paths.DatabaseBackupsDirectory, lib.Paths.DatabaseBackupsDirectory + "-moved");
        FileLinks.CreateJunction(lib.Paths.DatabaseBackupsDirectory, outside);
        try
        {
            Assert.Empty(health.ListBackups());
            await Assert.ThrowsAnyAsync<IOException>(() => health.CreateVerifiedBackupAsync("manual", Ct)); // UnsafePathException
            var through = await health.ValidateBackupAsync(Path.Combine(lib.Paths.DatabaseBackupsDirectory, Path.GetFileName(good.Path)), Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => health.ScheduleRestoreAsync(through, Ct));
            Assert.Empty((await health.PlanRetentionAsync(Ct)).ToDelete);

            // A marker written by someone else that points through the junction is refused at start-up.
            DatabaseRestorer.WriteMarker(lib.Paths, new ScheduledRestore(Path.Combine(lib.Paths.DatabaseBackupsDirectory, Path.GetFileName(good.Path)), through.Sha256, TestLibrary.Start));
            var paths = lib.Paths;
            lib.CloseKeepingFiles();
            var live = DatabaseHealthService.Sha256Of(paths.DatabaseFile);
            var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)!;
            Assert.False(outcome.Succeeded);
            Assert.Equal(live, DatabaseHealthService.Sha256Of(paths.DatabaseFile));
            Assert.Equal(before, FileLinks.Fingerprint(outside)); // nothing written to or deleted from the target
        }
        finally
        {
            Directory.Delete(lib.Paths.DatabaseBackupsDirectory); // removes the junction only
        }
    }

    [Theory]
    [InlineData(@"..\..\outside.db")]
    [InlineData(@"C:\Windows\System32\config\SAM.db")]
    [InlineData(@"\\?\C:\x\archivex.db")]
    public async Task A_scheduled_restore_naming_anything_but_a_backup_in_the_backups_folder_is_refused(string target)
    {
        using var dir = new TestDirectory();
        var lib = await CreateAsync(dir, start: false);
        await lib.AddReferencedAsync("a.txt");
        var paths = lib.Paths;
        var path = Path.IsPathRooted(target) ? target : Path.Combine(paths.DatabaseBackupsDirectory, target);
        DatabaseRestorer.WriteMarker(paths, new ScheduledRestore(path, new string('0', 64), TestLibrary.Start));
        lib.CloseKeepingFiles();
        var live = DatabaseHealthService.Sha256Of(paths.DatabaseFile);

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, TestLibrary.Start, NullLogger.Instance)!;

        Assert.False(outcome.Succeeded);
        Assert.Equal(live, DatabaseHealthService.Sha256Of(paths.DatabaseFile));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(paths.DatabaseFile)!, "preserved"))); // nothing was moved
        Assert.False(File.Exists(DatabaseRestorer.JournalPath(paths)));
    }

    [Fact]
    public async Task Retention_and_partial_cleanup_delete_only_their_own_names_inside_the_backups_folder()
    {
        using var lib = await CreateAsync(start: false);
        await lib.AddReferencedAsync("a.txt");
        var victim = lib.Directory.Combine("victim.db");
        await File.WriteAllTextAsync(victim, "precious", Ct);
        var store = new BackupStore(lib.Paths, 5);

        Assert.False(store.Delete(new BackupInfo(victim, "victim.db", new FileInfo(victim).Length, TestLibrary.Start)));
        Assert.False(store.Delete(new BackupInfo(Path.Combine(lib.Paths.DatabaseBackupsDirectory, @"..\..\victim.db"), "victim.db", 8, TestLibrary.Start)));
        Directory.CreateDirectory(lib.Paths.DatabaseBackupsDirectory);
        var notPartial = Path.Combine(lib.Paths.DatabaseBackupsDirectory, "notes.txt");
        await File.WriteAllTextAsync(notPartial, "mine", Ct);
        Assert.False(store.DeletePartial(notPartial));
        Assert.False(store.DeletePartial(victim + ".partial"));

        Assert.Equal("precious", await File.ReadAllTextAsync(victim, Ct));
        Assert.True(File.Exists(notPartial));
    }

    [Fact]
    public async Task Recovery_diagnostics_are_redacted()
    {
        using var lib = await CreateAsync();
        var personal = Path.Combine(lib.Directory.Path, "Özel Belgeler", "vergi-beyanı.db");
        LibraryMarkers.WriteDamage(lib.Paths, new DatabaseDamageRecord(TestLibrary.Start, "check", DatabaseCheckLevel.Quick, [$"cannot read {personal}"]));
        DatabaseRestorer.WriteOutcome(lib.Paths, new RestoreOutcome(false, "x.db", null, $"failed near {personal}", TestLibrary.Start));
        var diagnostics = lib.Get<DiagnosticsService>();

        var snapshot = await diagnostics.GetSnapshotAsync(Ct);
        var report = DecodedJson(await diagnostics.BuildReportAsync(new DiagnosticExportOptions(), Ct));

        Assert.NotNull(snapshot.Recovery!.Damage);
        Assert.Contains("\"recovery\"", await diagnostics.BuildReportAsync(new DiagnosticExportOptions(), Ct), StringComparison.Ordinal);
        foreach (var leak in new[] { "Özel Belgeler", "vergi-beyanı", lib.Directory.Path, Environment.UserName })
        {
            Assert.DoesNotContain(leak, report, StringComparison.OrdinalIgnoreCase);
        }
    }
}
