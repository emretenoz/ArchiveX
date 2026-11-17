using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using ArchiveX.Infrastructure.Persistence.Migrations;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>Test seams for backup failure injection. Production uses none.</summary>
internal sealed class BackupHooks
{
    /// <summary>Called after every copied step with the pages done so far (crash/cancel/disk-full simulation).</summary>
    public Action<long>? AfterStep { get; init; }

    /// <summary>Pages per <c>sqlite3_backup_step</c>; small values make tests interruptible.</summary>
    public int PagesPerStep { get; init; } = DatabaseBackup.DefaultPagesPerStep;
}

internal static class DatabaseBackup
{
    public const string PartialSuffix = ".partial";
    public const int DefaultPagesPerStep = 1024; // 4 MiB with the default page size: bounded memory, responsive cancellation

    private const int SqliteOk = 0;
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteFull = 13;
    private const int SqliteDone = 101;

    /// <summary>
    /// Consistent copy via SQLite's online backup API, published under <paramref name="destinationPath"/> only once it is
    /// complete and flushed. Refuses to overwrite an existing file. With <paramref name="dataRoot"/> (ArchiveX's own backups
    /// folder), every folder between the data root and the destination must be a real folder and stays pinned while the backup
    /// is written (Phase 9), so a link cannot redirect the copy of the catalog elsewhere.
    /// </summary>
    public static void Write(SqliteConnection source, string destinationPath, string? dataRoot = null)
    {
        var partial = WritePartial(source, destinationPath, dataRoot, null, null, CancellationToken.None);
        Publish(partial, destinationPath, dataRoot);
    }

    /// <summary>
    /// Phase 10: writes the backup to <c>&lt;destination&gt;.partial</c> page by page (cancellable, with progress), converts it to
    /// a single self-contained file and flushes it to disk. Returns the partial path; nothing is visible as a backup until
    /// <see cref="Publish"/>. On failure or cancellation the partial file is removed.
    /// </summary>
    public static string WritePartial(SqliteConnection source, string destinationPath, string? dataRoot, IProgress<BackupProgress>? progress, BackupHooks? hooks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        destinationPath = PathPolicy.Require(destinationPath, "backup path");
        if (File.Exists(destinationPath))
        {
            throw new IOException($"Backup destination already exists: {destinationPath}");
        }

        var folder = Path.GetDirectoryName(destinationPath)!;
        var partial = destinationPath + PartialSuffix;
        using var pinned = Pin(dataRoot, folder);
        Directory.CreateDirectory(folder);
        RemoveFile(pinned, partial); // a stale partial (or a planted link) is removed as itself, never written through

        try
        {
            var cs = new SqliteConnectionStringBuilder
            {
                DataSource = partial,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString();
            using (var destination = new SqliteConnection(cs))
            {
                destination.Open();
                Copy(source, destination, progress, hooks, cancellationToken);

                // A backup is a single self-contained file: rollback-journal mode, so it can be opened read-only for
                // validation without -wal/-shm companions (the live database stays in WAL mode).
                using var command = destination.CreateCommand();
                command.CommandText = "PRAGMA journal_mode = DELETE";
                command.ExecuteScalar();
            }

            // Durability before the rename: the published name must never refer to bytes still in the OS cache only.
            using (var stream = new FileStream(partial, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                stream.Flush(flushToDisk: true);
            }

            return partial;
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            TryRemove(pinned, partial);
            throw;
        }
    }

    /// <summary>Renames a completed partial backup to its final name (never replacing an existing file).</summary>
    public static void Publish(string partialPath, string destinationPath, string? dataRoot)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(destinationPath))!;
        using var pinned = Pin(dataRoot, folder);
        if (pinned is not null)
        {
            pinned.MoveFile(Path.GetFileName(partialPath), pinned, Path.GetFileName(destinationPath), replace: false);
        }
        else
        {
            File.Move(partialPath, destinationPath, overwrite: false);
        }
    }

    /// <summary>Removes a partial backup (validation failed or the operation was cancelled).</summary>
    public static void Discard(string partialPath, string? dataRoot)
    {
        using var pinned = Pin(dataRoot, Path.GetDirectoryName(Path.GetFullPath(partialPath))!);
        TryRemove(pinned, partialPath);
    }

    private static void Copy(SqliteConnection source, SqliteConnection destination, IProgress<BackupProgress>? progress, BackupHooks? hooks, CancellationToken ct)
    {
        var backup = SQLitePCL.raw.sqlite3_backup_init(destination.Handle, "main", source.Handle, "main");
        if (backup is null || backup.IsInvalid)
        {
            throw Error(SQLitePCL.raw.sqlite3_errcode(destination.Handle), "The backup could not be started");
        }

        var rc = SqliteOk;
        var finish = SqliteOk;
        var busyRetries = 0;
        try
        {
            var step = Math.Max(1, hooks?.PagesPerStep ?? DefaultPagesPerStep);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                rc = SQLitePCL.raw.sqlite3_backup_step(backup, step);
                var total = SQLitePCL.raw.sqlite3_backup_pagecount(backup);
                var done = total - SQLitePCL.raw.sqlite3_backup_remaining(backup);
                if (rc == SqliteDone)
                {
                    progress?.Report(new BackupProgress(BackupStage.Copying, total, total));
                    break;
                }

                if (rc is SqliteBusy or SqliteLocked)
                {
                    // A writer holds a lock; WAL readers rarely see this. Bounded wait, then give up honestly.
                    if (++busyRetries > 200)
                    {
                        throw Error(rc, "The database stayed busy; the backup was not completed");
                    }

                    Thread.Sleep(25);
                    continue;
                }

                if (rc != SqliteOk)
                {
                    throw Error(rc, "The backup failed");
                }

                busyRetries = 0;
                progress?.Report(new BackupProgress(BackupStage.Copying, done, total));
                hooks?.AfterStep?.Invoke(done);
            }
        }
        finally
        {
            finish = SQLitePCL.raw.sqlite3_backup_finish(backup);
        }

        if (finish != SqliteOk)
        {
            throw Error(finish, "The backup could not be finished");
        }
    }

    private static Exception Error(int rc, string what)
    {
        var message = $"{what} (SQLite error {rc}: {SQLitePCL.raw.sqlite3_errstr(rc).utf8_to_string()}).";
        return rc == SqliteFull
            ? new DatabaseFullException("The backup could not be written because the drive is full. No backup was created.")
            : new IOException(message);
    }

    private static OwnedDirectory? Pin(string? dataRoot, string folder) =>
        dataRoot is not null && PathPolicy.IsWithin(dataRoot, folder, allowEqual: false)
            ? OwnedDirectory.Open(dataRoot, Path.GetRelativePath(Path.GetFullPath(dataRoot), folder))
            : null;

    private static void RemoveFile(OwnedDirectory? pinned, string path)
    {
        if (pinned is not null)
        {
            pinned.DeleteFile(Path.GetFileName(path));
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void TryRemove(OwnedDirectory? pinned, string path)
    {
        try
        {
            RemoveFile(pinned, path);
            RemoveFile(pinned, path + "-journal");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next backup or the temporary-data cleanup; it is never listed as a backup.
        }
    }

    /// <summary>Applied migrations recorded in a database (empty when it has no ArchiveX history table).</summary>
    public static IReadOnlyDictionary<int, (string Name, string Checksum)> ReadHistory(SqliteConnection connection)
    {
        var hasTable = connection.Scalar<long>(null,
            "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $name", ("$name", MigrationRunner.BookkeepingTable)) > 0;
        var result = new Dictionary<int, (string, string)>();
        if (!hasTable)
        {
            return result;
        }

        using var command = connection.Command(null, $"SELECT version, name, checksum FROM {MigrationRunner.BookkeepingTable}");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));
        }

        return result;
    }

    /// <summary>Problems with a recorded migration history compared with the scripts shipped in this build (read-only).</summary>
    public static IReadOnlyList<string> VerifyHistory(IReadOnlyDictionary<int, (string Name, string Checksum)> applied, IReadOnlyList<Migration> known)
    {
        var problems = new List<string>();
        if (applied.Count == 0)
        {
            problems.Add("No ArchiveX migration history was found.");
            return problems;
        }

        var max = applied.Keys.Max();
        if (max > known.Count)
        {
            problems.Add($"Schema version {max} was written by a newer ArchiveX (this build supports up to {known.Count}).");
        }

        if (!applied.Keys.Order().SequenceEqual(Enumerable.Range(1, applied.Count)))
        {
            problems.Add("The migration history has gaps.");
        }

        foreach (var (version, (name, checksum)) in applied.Where(a => a.Key >= 1 && a.Key <= known.Count).OrderBy(a => a.Key))
        {
            if (!string.Equals(known[version - 1].Checksum, checksum, StringComparison.Ordinal))
            {
                problems.Add($"Applied migration {version} ({name}) does not match the script shipped with this build.");
            }
        }

        return problems;
    }
}
