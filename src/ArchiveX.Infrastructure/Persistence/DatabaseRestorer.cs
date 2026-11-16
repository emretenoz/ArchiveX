using System.Globalization;
using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Applies a restore the user scheduled (and confirmed) in the previous session. Runs at start-up before anything opens
/// the database. Safety rules:
/// <list type="bullet">
/// <item>The backup must still have the SHA-256 it had when it was validated, and must pass <c>integrity_check</c> again.</item>
/// <item>The current database files (<c>.db</c>, <c>-wal</c>, <c>-shm</c>) are <b>moved</b> to <c>library/preserved/…</c>, never deleted.</item>
/// <item>The backup is copied (never moved) in under a temporary name, verified, then renamed into place.</item>
/// <item>Any failure puts the preserved files back; the marker is removed either way so a bad restore never loops.</item>
/// </list>
/// </summary>
public static class DatabaseRestorer
{
    private const string MarkerName = "restore-pending.json";
    private const string OutcomeName = "restore-outcome.json";

    public static RestoreOutcome? ApplyPendingRestore(IAppPaths paths, DateTimeOffset now, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        var marker = ReadMarker(paths);
        if (marker is null)
        {
            return null;
        }

        DeleteMarker(paths);
        var outcome = Apply(paths, marker, now, logger);
        WriteJson(Path.Combine(LibraryDirectory(paths), OutcomeName), outcome);
        return outcome;
    }

    internal static string LibraryDirectory(IAppPaths paths) => Path.GetDirectoryName(Path.GetFullPath(paths.DatabaseFile))!;

    internal static void WriteMarker(IAppPaths paths, ScheduledRestore restore) =>
        WriteJson(Path.Combine(LibraryDirectory(paths), MarkerName), restore);

    internal static ScheduledRestore? ReadMarker(IAppPaths paths) =>
        ReadJson<ScheduledRestore>(Path.Combine(LibraryDirectory(paths), MarkerName));

    internal static RestoreOutcome? ReadOutcome(IAppPaths paths) =>
        ReadJson<RestoreOutcome>(Path.Combine(LibraryDirectory(paths), OutcomeName));

    internal static bool DeleteMarker(IAppPaths paths)
    {
        var path = Path.Combine(LibraryDirectory(paths), MarkerName);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private static RestoreOutcome Apply(IAppPaths paths, ScheduledRestore marker, DateTimeOffset now, ILogger logger)
    {
        var name = Path.GetFileName(marker.BackupPath);
        RestoreOutcome Fail(string message, string? preserved = null)
        {
            logger.LogError("Database restore from {Backup} not applied: {Message}", marker.BackupPath, message);
            return new RestoreOutcome(false, name, preserved, message, now);
        }

        if (!File.Exists(marker.BackupPath))
        {
            return Fail("The backup file no longer exists. The current database was not changed.");
        }

        if (!string.Equals(DatabaseHealthService.Sha256Of(marker.BackupPath), marker.BackupSha256, StringComparison.Ordinal))
        {
            return Fail("The backup changed after it was validated. The current database was not changed.");
        }

        if (!PassesIntegrityCheck(marker.BackupPath, readOnly: true, out var why))
        {
            return Fail("The backup failed its integrity check: " + why + " The current database was not changed.");
        }

        var database = Path.GetFullPath(paths.DatabaseFile);
        var companions = new[] { database, database + "-wal", database + "-shm" };
        var preservedBase = Path.Combine(LibraryDirectory(paths), "preserved",
            "before-restore-" + now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
        var preserved = preservedBase;
        for (var i = 1; Directory.Exists(preserved); i++)
        {
            preserved = preservedBase + "-" + i.ToString(CultureInfo.InvariantCulture);
        }

        SqliteConnection.ClearAllPools();
        var moved = new List<(string From, string To)>();
        try
        {
            Directory.CreateDirectory(preserved);
            foreach (var file in companions.Where(File.Exists))
            {
                var target = Path.Combine(preserved, Path.GetFileName(file));
                File.Move(file, target);
                moved.Add((file, target));
            }

            var incoming = database + ".restoring";
            File.Copy(marker.BackupPath, incoming, overwrite: true);
            if (!PassesIntegrityCheck(incoming, readOnly: false, out why))
            {
                File.Delete(incoming);
                throw new InvalidDataException("The copied backup failed its integrity check: " + why);
            }

            File.Move(incoming, database);
            logger.LogWarning("Database restored from {Backup}; the previous database was preserved in {Preserved}", marker.BackupPath, preserved);
            return new RestoreOutcome(true, name, preserved,
                "The library database was restored from the backup. The previous database was kept in the preserved folder.", now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException)
        {
            // Put everything back exactly as it was.
            SqliteConnection.ClearAllPools();
            foreach (var (from, to) in moved.AsEnumerable().Reverse())
            {
                if (!File.Exists(from) && File.Exists(to))
                {
                    File.Move(to, from);
                }
            }

            return Fail("The restore could not be completed and was rolled back: " + ex.Message, preserved);
        }
    }

    private static bool PassesIntegrityCheck(string path, bool readOnly, out string? problem)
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
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check(10)";
            using var reader = command.ExecuteReader();
            var lines = new List<string>();
            while (reader.Read())
            {
                lines.Add(reader.GetString(0));
            }

            if (lines is ["ok"])
            {
                return true;
            }

            problem = string.Join("; ", lines);
            return false;
        }
        catch (SqliteException ex)
        {
            problem = ex.Message;
            return false;
        }
    }

    private static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, JobJson.Options));
        File.Move(temp, path, overwrite: true);
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JobJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
