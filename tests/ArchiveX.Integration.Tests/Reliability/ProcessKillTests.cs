using System.Diagnostics;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Storage;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using ArchiveX.Integration.Tests.Hybrid;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using static ArchiveX.Integration.Tests.Reliability.ReliabilityFixture;

namespace ArchiveX.Integration.Tests.Reliability;

/// <summary>
/// Phase 10: real process termination. <c>ArchiveX.CrashHelper</c> performs one operation in its own process on a synthetic
/// library under %TEMP%\ArchiveX.Tests, announces the point it reached, and is killed with <see cref="Process.Kill(bool)"/> (no
/// finally blocks, no disposal: the OS closes its handles). Recovery is then checked here. This is process-kill evidence only —
/// it says nothing about power loss, where the OS and the drive's write cache also lose data (see docs/BACKUP_RECOVERY.md).
/// </summary>
public class ProcessKillTests
{
    private static string HelperPath()
    {
        var configuration = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ? "Release" : "Debug";
        var path = Path.Combine(RepositoryLayout.Root, "tests", "Helpers", "ArchiveX.CrashHelper", "bin", configuration, "net10.0", "ArchiveX.CrashHelper.dll");
        Assert.True(File.Exists(path), "The crash helper is built with the solution: " + path);
        return path;
    }

    /// <summary>Starts the helper, waits for <paramref name="until"/> (or a line matching it), kills it, returns every line it printed.</summary>
    internal static async Task<List<string>> RunAndKillAsync(string root, string until, Func<string, bool>? killWhen = null, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(HelperPath());
        foreach (var arg in args.Take(1).Append(root).Concat(args.Skip(1)))
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        var lines = new List<string>();
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5)); // a safety net only: on a slow CI runner the automation helper (seed 3,000 items, run, undo) needed more than 2 min
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                lines.Add(line);
                if (killWhen?.Invoke(line) ?? string.Equals(line, until, StringComparison.Ordinal))
                {
                    process.Kill(entireProcessTree: true);
                    break;
                }
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(Ct);
        }

        // Lines printed between the kill decision and the actual termination.
        lines.AddRange((await process.StandardOutput.ReadToEndAsync(Ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.True(lines.Any(l => killWhen?.Invoke(l) ?? l == until), $"The helper never reached '{until}'. stderr: {await stderr}");
        return lines;
    }

    [Fact]
    public async Task Killing_the_process_between_commits_loses_no_committed_transaction_and_leaves_a_clean_database()
    {
        using var dir = new TestDirectory();
        var root = dir.Combine("appdata");
        var lines = await RunAndKillAsync(root, "COMMITTED 60", null, "commit-loop");
        var announced = lines.Where(l => l.StartsWith("COMMITTED ", StringComparison.Ordinal)).Select(l => int.Parse(l[10..], System.Globalization.CultureInfo.InvariantCulture)).Max();

        using var lib = await TestLibrary.OpenAsync(dir);

        Assert.True(lib.Database.State == DatabaseState.Ready, "not ready: " + lib.Database.FailureReason);
        Assert.True(lib.Database.PreviousSessionEndedUnexpectedly); // the deep start-up check ran
        var count = await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct);
        Assert.InRange(count, announced, announced + 1); // every announced commit survived; at most one more had committed
        Assert.Equal((true, 0L), BackupRestoreTests.Health(lib.Paths.DatabaseFile));
    }

    [Fact]
    public async Task Killing_the_process_during_a_backup_leaves_no_backup_and_the_next_backup_cleans_up()
    {
        using var dir = new TestDirectory();
        var root = dir.Combine("appdata");
        await RunAndKillAsync(root, "BACKUP-COPYING", null, "backup");
        var backups = Path.Combine(root, "library", "backups");
        Assert.Empty(Directory.GetFiles(backups, "*.db"));
        Assert.NotEmpty(Directory.GetFiles(backups, "*.partial"));

        using var lib = await TestLibrary.OpenAsync(dir);
        var health = lib.Get<IDatabaseHealth>();
        Assert.Empty(health.ListBackups()); // a partial is never offered
        var backup = await health.CreateVerifiedBackupAsync("manual", Ct);

        Assert.True(backup.IsRestorable);
        Assert.Empty(Directory.GetFiles(backups, "*.partial"));
        Assert.Equal(300, backup.Items);
    }

    [Theory]
    [InlineData("preserved:archivex.db", 22)]
    [InlineData("copied", 22)]
    [InlineData("verified", 22)]
    [InlineData("renamed", 20)]
    [InlineData("committed", 20)]
    public async Task Killing_the_process_during_a_restore_is_resolved_at_the_next_start(string step, int expectedItems)
    {
        using var dir = new TestDirectory();
        var root = dir.Combine("appdata");
        await RunAndKillAsync(root, "AT " + step, null, "restore", step);
        var paths = new Infrastructure.Paths.AppPaths(root);
        Assert.True(File.Exists(DatabaseRestorer.JournalPath(paths)));

        var outcome = DatabaseRestorer.ApplyPendingRestore(paths, DateTimeOffset.UtcNow, NullLogger.Instance)!;
        using var lib = await TestLibrary.OpenAsync(dir);

        Assert.True(outcome.ResumedAfterInterruption);
        Assert.False(outcome.KeepDatabaseClosed);
        Assert.Equal(DatabaseState.Ready, lib.Database.State);
        Assert.Equal(expectedItems, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal((true, 0L), BackupRestoreTests.Health(paths.DatabaseFile));
        Assert.Null(DatabaseRestorer.ApplyPendingRestore(paths, DateTimeOffset.UtcNow, NullLogger.Instance)); // nothing left to do
    }

    [Theory]
    [InlineData("import", "COPYING", false)]
    [InlineData("finalize", "FINALIZED", true)]
    public async Task Killing_the_process_during_an_import_is_recovered_and_the_original_is_untouched(string scenario, string point, bool blobInPlace)
    {
        using var dir = new TestDirectory();
        var root = dir.Combine("appdata");
        var source = HybridFixture.WriteFile(dir.Combine("originals", "büyük dosya.bin"), 6 * 1024 * 1024, 11);
        var original = HybridFixture.Snapshot(dir.Combine("originals"));
        await RunAndKillAsync(root, point, null, scenario, source);

        using var lib = await CreateAsync(dir, start: false);
        var report = await lib.Get<IImportRecovery>().RecoverAsync(Ct);
        var vault = await lib.VaultAsync();

        Assert.Equal(1, report.InterruptedJobs);
        Assert.Equal(blobInPlace ? 1 : 0, report.OrphanBlobsKept);
        Assert.Empty(Directory.EnumerateFiles(vault.Staging));
        Assert.Equal(0, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
        Assert.Equal(JobState.Interrupted, Assert.Single(await lib.Get<IImportJournal>().GetRecentAsync(5, Ct)).State);
        Assert.Equal(original, HybridFixture.Snapshot(dir.Combine("originals")));
        var again = await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(source), null, Ct);
        Assert.Equal(blobInPlace, again.Deduplicated);
        Assert.Equal(1, await lib.Catalog.CountItemsAsync(new ItemQuery(), Ct));
    }
}
