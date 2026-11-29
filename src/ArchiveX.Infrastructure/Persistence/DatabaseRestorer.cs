using System.Globalization;
using System.Text.RegularExpressions;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using ArchiveX.Infrastructure.Persistence.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>Test seam: called at each restore step ("preserved:&lt;file&gt;", "copied", "verified", "renamed") to simulate a kill.</summary>
internal sealed class RestoreHooks
{
    public Action<string>? At { get; init; }
}

/// <summary>
/// Applies a restore the user scheduled (and confirmed) in the previous session. Runs at start-up before anything opens
/// the database. Safety rules:
/// <list type="bullet">
/// <item>The backup must still have the SHA-256 it had when it was validated, must pass <c>integrity_check</c> again, and its
/// migration history must match this build's scripts with a schema it supports (Phase 10: ArchiveX may have been replaced by an
/// older build between scheduling and restarting).</item>
/// <item>The current database files (<c>.db</c>, <c>-wal</c>, <c>-shm</c>) are <b>moved</b> to <c>library/preserved/…</c>, never deleted.</item>
/// <item>The backup is copied (never moved) in under a temporary name, verified, then renamed into place.</item>
/// <item>Any failure puts the preserved files back; the marker is removed either way so a bad restore never loops.</item>
/// <item>Phase 10: every step is recorded in <c>library\restore-journal.json</c> before it happens. If the process is killed
/// mid-way, the next start finishes or rolls back the restore from the evidence on disk (the journal phase and which files are
/// where) before anything can create a new, empty database in place of the moved one.</item>
/// </list>
/// </summary>
public static partial class DatabaseRestorer
{
    private const string MarkerName = "restore-pending.json";
    private const string OutcomeName = "restore-outcome.json";
    internal const string JournalName = "restore-journal.json";
    internal const string RestoringSuffix = ".restoring";

    internal sealed record RestoreJournal(string BackupFileName, string BackupSha256, string PreservedName, RestorePhase Phase, DateTimeOffset StartedUtc, bool HadDatabase = true);

    internal enum RestorePhase
    {
        /// <summary>Checks passed; the current files are being moved to the preserved folder.</summary>
        Preserving = 0,

        /// <summary>The current files are preserved; the backup is being copied in and verified.</summary>
        Copying = 1,

        /// <summary>The verified copy has been renamed into place.</summary>
        Committed = 2,
    }

    public static RestoreOutcome? ApplyPendingRestore(IAppPaths paths, DateTimeOffset now, ILogger logger) =>
        ApplyPendingRestore(paths, now, logger, EmbeddedMigrations.All, null);

    internal static RestoreOutcome? ApplyPendingRestore(IAppPaths paths, DateTimeOffset now, ILogger logger, IReadOnlyList<Migration> migrations, RestoreHooks? hooks)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(migrations);

        // An interrupted restore is resolved first, before anything else may touch the library folder.
        if (File.Exists(JournalPath(paths)))
        {
            var resolved = CompleteInterrupted(paths, ReadJournal(paths), now, logger, migrations);
            DeleteMarker(paths); // a marker can only be left over from the interrupted attempt itself
            TryWriteOutcome(paths, resolved, logger);
            return resolved;
        }

        var marker = ReadMarker(paths);
        if (marker is null)
        {
            if (File.Exists(MarkerPath(paths)))
            {
                DeleteMarker(paths); // unreadable or oversized: never acted upon
                var unreadable = new RestoreOutcome(false, "?", null, "The scheduled restore could not be read. The current database was not changed.", now);
                TryWriteOutcome(paths, unreadable, logger);
                return unreadable;
            }

            return null;
        }

        var outcome = Apply(paths, marker, now, logger, migrations, hooks);
        TryWriteOutcome(paths, outcome, logger);
        return outcome;
    }

    /// <summary>
    /// The outcome file only feeds the Recovery page of later sessions. Failing to write it (a full drive, for example) must
    /// not turn a finished restore or rollback into an exception: the outcome is still returned and shown in this session.
    /// </summary>
    private static void TryWriteOutcome(IAppPaths paths, RestoreOutcome outcome, ILogger logger)
    {
        try
        {
            WriteOutcome(paths, outcome);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The restore outcome could not be saved; it is reported for this session only");
        }
    }

    internal static string LibraryDirectory(IAppPaths paths) => Path.GetDirectoryName(Path.GetFullPath(paths.DatabaseFile))!;

    private static string MarkerPath(IAppPaths paths) => Path.Combine(LibraryDirectory(paths), MarkerName);

    internal static string JournalPath(IAppPaths paths) => Path.Combine(LibraryDirectory(paths), JournalName);

    internal static void WriteMarker(IAppPaths paths, ScheduledRestore restore) => LibraryMarkers.WriteJson(paths, MarkerName, restore);

    internal static ScheduledRestore? ReadMarker(IAppPaths paths) => LibraryMarkers.ReadJson<ScheduledRestore>(MarkerPath(paths));

    internal static RestoreOutcome? ReadOutcome(IAppPaths paths) => LibraryMarkers.ReadJson<RestoreOutcome>(Path.Combine(LibraryDirectory(paths), OutcomeName));

    internal static void WriteOutcome(IAppPaths paths, RestoreOutcome outcome) => LibraryMarkers.WriteJson(paths, OutcomeName, outcome);

    internal static bool DeleteMarker(IAppPaths paths)
    {
        if (!File.Exists(MarkerPath(paths)))
        {
            return false;
        }

        LibraryMarkers.Delete(paths, MarkerName);
        return !File.Exists(MarkerPath(paths));
    }

    private static RestoreJournal? ReadJournal(IAppPaths paths) => LibraryMarkers.ReadJson<RestoreJournal>(JournalPath(paths));

    /// <summary>
    /// Check #2 (CHECK2-033): a backup can hold a file operation that was approved but had not run yet. Its approval belongs to the moment
    /// it was given, not to the moment the backup comes back, so in the restored copy such a job waits for the user (Interrupted: Resume
    /// or Roll back on the Operations page, with every file checked again first) instead of starting by itself. Jobs that were running
    /// become Interrupted at start-up anyway. Runs on the copy before it is verified and put in place.
    /// </summary>
    internal static int HoldRestoredFileOperations(string databaseFile, ILogger logger)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databaseFile, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        if (connection.Scalar<long>(null, "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = 'BackgroundJobs'") == 0)
        {
            return 0;
        }

        var held = connection.Execute(null, """
            UPDATE BackgroundJobs SET state = 6, error = 'Restored from a backup: approved before, waits for your decision.'
            WHERE job_type = 'FileOperation' AND state = 0
            """);
        if (held > 0)
        {
            logger.LogWarning("{Count} approved file operation(s) in the restored backup wait for the user instead of running", held);
        }

        // Check #2 final re-audit (§4, CHECK2-033 residual): imports, automation runs and reverts, and plugin classifications in a restored
        // backup were also decisions of that earlier moment, and they resume by themselves (Automatic policy, including the ones that were
        // running when the backup was taken). They are paused (Resume on the Background Tasks page continues them); a plugin
        // classification cannot pause and is cancelled (start it again if it is still wanted).
        var paused = connection.Execute(null, """
            UPDATE BackgroundJobs SET state = 2, state_reason = 'Restored from a backup: paused until you resume it.',
                error = 'Restored from a backup: started before, waits for your decision.'
            WHERE job_type IN ('ManagedImport', 'AutomationRun', 'AutomationRevert') AND state IN (0, 1, 6)
            """);
        var cancelled = connection.Execute(null, """
            UPDATE BackgroundJobs SET state = 5, state_reason = 'Restored from a backup: cancelled; start it again if it is still wanted.',
                error = 'Restored from a backup: started before, not run again by itself.'
            WHERE job_type = 'PluginClassification' AND state IN (0, 1, 6)
            """);
        // Check #2 safety re-audit (round 4, 033 residual): a pending vault restore and a pending folder removal also started by
        // themselves. A folder removal is paused like the jobs above; until the user decides, the catalog stays as the backup left it
        // (the folder marked removed, its remaining items not yet in Trash): Resume finishes the removal; adding the folder again keeps
        // it (the removal then has nothing left to do). A vault restore cannot pause; it waits on the Recovery page (Interrupted, the
        // policy it already has after an interruption: the folder with the copies may be gone).
        var removals = connection.Execute(null, """
            UPDATE BackgroundJobs SET state = 2,
                state_reason = 'Restored from a backup: the folder removal is paused. Resume it to finish, or add the folder again to keep it.',
                error = 'Restored from a backup: started before, waits for your decision.'
            WHERE job_type = 'SourceRemoval' AND state IN (0, 1, 6)
            """);
        var restores = connection.Execute(null, """
            UPDATE BackgroundJobs SET state = 6, state_reason = 'Restored from a backup: waits for your decision.',
                error = 'Restored from a backup: requested before, waits for your decision.'
            WHERE job_type = 'BlobRestore' AND state IN (0, 1)
            """);
        paused += removals;
        held += restores;
        if (paused + cancelled > 0 || restores > 0)
        {
            logger.LogWarning("Restored backup: {Paused} job(s) paused, {Cancelled} cancelled and {Restores} vault restore(s) held instead of resuming by themselves",
                paused, cancelled, restores);
        }

        return held + paused + cancelled;
    }

    private static RestoreOutcome Apply(IAppPaths paths, ScheduledRestore marker, DateTimeOffset now, ILogger logger, IReadOnlyList<Migration> migrations, RestoreHooks? hooks)
    {
        var name = Path.GetFileName(marker.BackupPath ?? string.Empty);
        RestoreOutcome Fail(string message, string? preserved = null)
        {
            logger.LogError("Database restore from {Backup} not applied: {Message}", name, message);
            DeleteMarker(paths);
            return new RestoreOutcome(false, name, preserved, message, now);
        }

        // Phase 9: the marker is a file on disk and is not trusted blindly. Only a regular .db file inside the backups folder
        // (as written and as resolved) is restored; a link or any other path is refused before anything is touched.
        var backupCheck = PathPolicy.Check(marker.BackupPath);
        if (!backupCheck.IsValid
            || !string.Equals(Path.GetExtension(backupCheck.FullPath), ".db", StringComparison.OrdinalIgnoreCase)
            || !PathPolicy.IsWithin(paths.DatabaseBackupsDirectory, backupCheck.FullPath!, allowEqual: false)
            || (SafeFileSystem.TryGetFinalPath(backupCheck.FullPath!) is { } resolvedBackup
                && SafeFileSystem.TryGetFinalPath(paths.DatabaseBackupsDirectory) is { } resolvedBackups
                && !PathPolicy.IsWithin(resolvedBackups, resolvedBackup, allowEqual: false)))
        {
            return Fail("The scheduled backup is not a file in the ArchiveX backups folder. The current database was not changed.");
        }

        if (!File.Exists(marker.BackupPath))
        {
            return Fail("The backup file no longer exists. The current database was not changed.");
        }

        if (SafeFileSystem.Inspect(marker.BackupPath).IsReparsePoint || SafeFileSystem.Inspect(paths.DatabaseBackupsDirectory).IsReparsePoint)
        {
            return Fail("The scheduled backup (or the backups folder) is a link. The current database was not changed.");
        }

        if (!string.Equals(DatabaseHealthService.Sha256Of(marker.BackupPath), marker.BackupSha256, StringComparison.Ordinal))
        {
            return Fail("The backup changed after it was validated. The current database was not changed.");
        }

        if (!Verify(marker.BackupPath, readOnly: true, migrations, out var why))
        {
            return Fail("The backup cannot be restored by this ArchiveX: " + why + " The current database was not changed.");
        }

        var database = Path.GetFullPath(paths.DatabaseFile);
        var companions = new[] { database, database + "-wal", database + "-shm" };
        var preservedName = "before-restore-" + now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var preservedRoot = Path.Combine(LibraryDirectory(paths), "preserved");
        var candidate = preservedName;
        for (var i = 1; Directory.Exists(Path.Combine(preservedRoot, candidate)); i++)
        {
            candidate = preservedName + "-" + i.ToString(CultureInfo.InvariantCulture);
        }

        preservedName = candidate;
        var preserved = Path.Combine(preservedRoot, preservedName);

        // Phase 10: journal first, then the marker goes. From here on a kill is resolved from the journal at the next start.
        var journal = new RestoreJournal(name, marker.BackupSha256, preservedName, RestorePhase.Preserving, now, File.Exists(database));
        LibraryMarkers.WriteJson(paths, JournalName, journal);
        DeleteMarker(paths);

        SqliteConnection.ClearAllPools();
        var moved = new List<string>();
        var renamed = false;
        OwnedDirectory? library = null;
        OwnedDirectory? keep = null;
        try
        {
            // Phase 9: library\ and library\preserved\<stamp>\ must be real folders; moves and deletes go by handle.
            var (anchor, relative) = Anchor(paths, LibraryDirectory(paths));
            library = OwnedDirectory.Open(anchor, relative, create: false);
            keep = OwnedDirectory.Open(anchor, Path.Combine(relative, "preserved", preservedName));
            foreach (var file in companions.Where(File.Exists))
            {
                library.MoveFile(Path.GetFileName(file), keep, Path.GetFileName(file), replace: false);
                moved.Add(Path.GetFileName(file));
                hooks?.At?.Invoke("preserved:" + Path.GetFileName(file));
            }

            LibraryMarkers.WriteJson(paths, JournalName, journal with { Phase = RestorePhase.Copying });
            var incoming = database + RestoringSuffix;
            library.DeleteFile(Path.GetFileName(incoming)); // a leftover (or a planted link) is removed as itself, never written through
            CopyDurably(marker.BackupPath, incoming);
            hooks?.At?.Invoke("copied");
            HoldRestoredFileOperations(incoming, logger);
            if (!Verify(incoming, readOnly: false, migrations, out why))
            {
                SqliteConnection.ClearAllPools();
                library.DeleteFile(Path.GetFileName(incoming));
                throw new InvalidDataException("The copied backup failed its integrity check: " + why);
            }

            SqliteConnection.ClearAllPools();
            hooks?.At?.Invoke("verified");
            library.MoveFile(Path.GetFileName(incoming), library, Path.GetFileName(database), replace: false);
            renamed = true;

            // Point of no return: the verified copy is the live database. What follows is bookkeeping, and its failure (a full
            // drive, a locked marker file) must never run the rollback below — that would move the previous database's -wal and
            // -shm next to a different database file, which SQLite would then replay into it. A journal left at "Copying" is
            // resolved at the next start from the files on disk (restored copy in place and verified → restore complete).
            try
            {
                hooks?.At?.Invoke("renamed");
                LibraryMarkers.WriteJson(paths, JournalName, journal with { Phase = RestorePhase.Committed });
                hooks?.At?.Invoke("committed");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The restore journal could not be updated after the restored database was put in place; the restore stands");
            }

            logger.LogWarning("Database restored from {Backup}; the previous database was preserved in {Preserved}", name, preserved);
            var outcome = new RestoreOutcome(true, name, preserved,
                "The library database was restored from the backup. The previous database was kept in the preserved folder.", now);
            TryWriteOutcome(paths, outcome, logger);
            LibraryMarkers.Delete(paths, JournalName);
            LibraryMarkers.DeleteDamage(paths); // a damage record described the database that was just replaced
            return outcome;
        }
        catch (Exception ex) when (!renamed && ex is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
        {
            // Put everything back exactly as it was. Only reachable before the rename: the live name is still free.
            SqliteConnection.ClearAllPools();
            TryRemoveIncoming(library, Path.GetFileName(database) + RestoringSuffix, logger);
            var restoredAll = true;
            if (library is not null && keep is not null)
            {
                foreach (var file in moved.AsEnumerable().Reverse())
                {
                    try
                    {
                        if (!library.FileExists(file) && keep.FileExists(file))
                        {
                            keep.MoveFile(file, library, file, replace: false);
                        }
                    }
                    catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
                    {
                        restoredAll = false;
                        logger.LogError(inner, "Could not put {File} back after a failed restore", file);
                    }
                }
            }

            if (restoredAll)
            {
                LibraryMarkers.Delete(paths, JournalName);
                return Fail("The restore could not be completed and was rolled back: " + ex.Message, preserved);
            }

            // The journal stays: the next start tries the rollback again before any database is created.
            return new RestoreOutcome(false, name, preserved,
                "The restore failed and the previous database could not be put back automatically. It is safe in the preserved folder; ArchiveX keeps the library closed until it is back.",
                now)
            { KeepDatabaseClosed = true };
        }
        finally
        {
            keep?.Dispose();
            library?.Dispose();
        }
    }

    /// <summary>
    /// Phase 10: resolves a restore that was interrupted (process killed) using the journal and the files actually present.
    /// Committed → done. Otherwise: if the live database exists it is either the untouched original (nothing was moved yet) or
    /// the renamed, restored copy (moved original present) — the latter is accepted only when it verifies, else it is set aside
    /// and the original goes back. If the live database is missing, the preserved originals go back. A journal that names
    /// anything but an ArchiveX preserved folder is never acted upon.
    /// </summary>
    private static RestoreOutcome CompleteInterrupted(IAppPaths paths, RestoreJournal? journal, DateTimeOffset now, ILogger logger, IReadOnlyList<Migration> migrations)
    {
        var database = Path.GetFullPath(paths.DatabaseFile);
        var dbName = Path.GetFileName(database);
        var companions = new[] { dbName, dbName + "-wal", dbName + "-shm" };
        if (journal is null || !PreservedNamePattern().IsMatch(journal.PreservedName ?? string.Empty) || !PathPolicy.IsSafeName(journal.BackupFileName))
        {
            logger.LogError("An interrupted restore was found but its record cannot be trusted; nothing was changed");
            return Closed(File.Exists(database)
                ? "An interrupted restore was found, but its record is damaged. Nothing was changed; the current database is used."
                : "An interrupted restore was found, but its record is damaged and the library database is missing. Nothing was changed. Your previous database is in library\\preserved; ArchiveX keeps the library closed so that no empty library is created in its place.",
                keepClosed: !File.Exists(database), deleteJournal: File.Exists(database));
        }

        var preserved = Path.Combine(LibraryDirectory(paths), "preserved", journal.PreservedName!);
        var (anchor, relative) = Anchor(paths, LibraryDirectory(paths));
        SqliteConnection.ClearAllPools();
        try
        {
            using var library = OwnedDirectory.Open(anchor, relative, create: false);
            library.DeleteFile(dbName + RestoringSuffix); // a copy of the backup (the backup itself is untouched)
            if (journal.Phase == RestorePhase.Committed)
            {
                logger.LogWarning("An interrupted restore from {Backup} had completed; finishing", journal.BackupFileName);
                return Done(true, "The restore had completed before ArchiveX stopped. The previous database is in the preserved folder.");
            }

            using var keep = Directory.Exists(preserved) ? OwnedDirectory.Open(anchor, Path.Combine(relative, "preserved", journal.PreservedName!), create: false) : null;
            var originalMoved = keep?.FileExists(dbName) == true;
            if (library.FileExists(dbName))
            {
                if (!originalMoved)
                {
                    // Killed before the original was moved: nothing changed.
                    MoveBack(library, keep, companions.Skip(1));
                    return Done(false, "The restore was interrupted before it changed anything. The current database is used; schedule the restore again if you still want it.");
                }

                // The original was moved and a database is in place: the verified copy was renamed but the journal not updated.
                if (Verify(database, readOnly: false, migrations, out var why))
                {
                    logger.LogWarning("An interrupted restore from {Backup} is completed (the restored copy verified)", journal.BackupFileName);
                    return Done(true, "The restore had been interrupted after the restored copy was put in place; the copy verified and is used. The previous database is in the preserved folder.");
                }

                SqliteConnection.ClearAllPools();
                library.MoveFile(dbName, keep!, "failed-restore-" + dbName, replace: false);
                logger.LogError("The restored copy from an interrupted restore did not verify ({Why}); rolling back", why);
            }

            MoveBack(library, keep, companions);
            if (!library.FileExists(dbName) && !journal.HadDatabase)
            {
                return Done(false, "The restore was interrupted before the restored copy was in place. There was no previous database; schedule the restore again.");
            }

            if (!library.FileExists(dbName))
            {
                return Closed("An interrupted restore was found and the library database is missing. Your previous database could not be found in the preserved folder, so ArchiveX keeps the library closed instead of creating an empty one.",
                    keepClosed: true, deleteJournal: false);
            }

            logger.LogWarning("An interrupted restore from {Backup} was rolled back", journal.BackupFileName);
            return Done(false, "The restore was interrupted and has been rolled back: the previous database was put back unchanged.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            logger.LogError(ex, "An interrupted restore could not be resolved");
            return Closed("An interrupted restore could not be resolved automatically: " + ex.Message + " Your previous database is in library\\preserved; ArchiveX keeps the library closed.",
                keepClosed: !File.Exists(database), deleteJournal: false);
        }

        RestoreOutcome Done(bool succeeded, string message)
        {
            LibraryMarkers.Delete(paths, JournalName);
            if (succeeded)
            {
                LibraryMarkers.DeleteDamage(paths);
            }

            return new RestoreOutcome(succeeded, journal.BackupFileName, preserved, message, now) { ResumedAfterInterruption = true };
        }

        RestoreOutcome Closed(string message, bool keepClosed, bool deleteJournal)
        {
            if (deleteJournal)
            {
                LibraryMarkers.Delete(paths, JournalName);
            }

            return new RestoreOutcome(false, journal?.BackupFileName ?? "?", null, message, now) { ResumedAfterInterruption = true, KeepDatabaseClosed = keepClosed };
        }
    }

    /// <summary>
    /// Removes the copy of the backup left under the temporary name by a failed attempt (it can be as large as the database,
    /// and the usual reason for the failure is a full drive). The backup itself is never touched.
    /// </summary>
    private static void TryRemoveIncoming(OwnedDirectory? library, string incomingName, ILogger logger)
    {
        if (library is null)
        {
            return;
        }

        try
        {
            library.DeleteFile(incomingName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The temporary copy {File} of a failed restore could not be removed; the next restore removes it", incomingName);
        }
    }

    private static void MoveBack(OwnedDirectory library, OwnedDirectory? keep, IEnumerable<string> names)
    {
        if (keep is null)
        {
            return;
        }

        foreach (var file in names)
        {
            if (!library.FileExists(file) && keep.FileExists(file))
            {
                keep.MoveFile(file, library, file, replace: false);
            }
        }
    }

    [GeneratedRegex(@"^before-restore-\d{8}T\d{6}Z(-\d{1,4})?$", RegexOptions.CultureInvariant)]
    private static partial Regex PreservedNamePattern();

    /// <summary>The data root as anchor and <paramref name="folder"/> relative to it (or the folder itself when outside).</summary>
    internal static (string Anchor, string Relative) Anchor(IAppPaths paths, string folder)
    {
        var root = Path.GetFullPath(paths.Root);
        var full = Path.GetFullPath(folder);
        return PathPolicy.IsWithin(root, full, allowEqual: false) ? (root, Path.GetRelativePath(root, full)) : (full, string.Empty);
    }

    private static void CopyDurably(string source, string destination)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024);
        input.CopyTo(output, 1024 * 1024);
        output.Flush(flushToDisk: true);
    }

    /// <summary>integrity_check, plus (Phase 10) an ArchiveX migration history this build can open.</summary>
    private static bool Verify(string path, bool readOnly, IReadOnlyList<Migration> migrations, out string? problem)
    {
        problem = null;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
                Pooling = false,
            }.ToString());
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA integrity_check(10)";
                using var reader = command.ExecuteReader();
                var lines = new List<string>();
                while (reader.Read())
                {
                    lines.Add(reader.GetString(0));
                }

                if (lines is not ["ok"])
                {
                    problem = string.Join("; ", lines);
                    return false;
                }
            }

            var history = DatabaseBackup.VerifyHistory(DatabaseBackup.ReadHistory(connection), migrations);
            if (history.Count > 0)
            {
                problem = string.Join(" ", history);
                return false;
            }

            return true;
        }
        catch (SqliteException ex)
        {
            problem = ex.Message;
            return false;
        }
    }
}
