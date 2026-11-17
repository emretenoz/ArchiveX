using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Security;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>Outcome of probing the library database before it is opened for writing.</summary>
internal sealed record ProbeResult(DatabaseFailureKind Kind, IReadOnlyList<string> Findings)
{
    public static ProbeResult Healthy { get; } = new(DatabaseFailureKind.None, []);

    public bool IsHealthy => Kind == DatabaseFailureKind.None;

    /// <summary>
    /// The file could not be read for a reason that usually passes within moments (busy/locked, an I/O error or a sharing
    /// violation while another process — antivirus, a process that was just terminated — still holds the files).
    /// </summary>
    public bool Transient { get; init; }
}

/// <summary>
/// Phase 10: start-up check of the library database that never writes to it. Always cheap: the file header, page count against
/// the file size and a read of the schema. Deep (<c>PRAGMA quick_check</c> or <c>integrity_check</c>) only when there is a reason:
/// the previous session ended unexpectedly, or an earlier check recorded damage (<see cref="DatabaseDamageRecord"/>). The probe's
/// connection is opened without pooling and with <c>SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE</c>, so closing it cannot checkpoint the WAL
/// into a damaged file; reading through the WAL is SQLite's own crash recovery and does not modify the database file.
/// </summary>
internal static class DatabaseProbe
{
    private static readonly byte[] Header = "SQLite format 3\0"u8.ToArray();
    private const int NoCheckpointOnClose = 1006; // SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE
    private const int MaxFindings = 20;

    /// <summary>
    /// A read-only view of a database that is not open for normal use (damaged or refused): no pooling, <c>query_only</c>, and no
    /// checkpoint when it closes, so inspecting it never writes to the file.
    /// </summary>
    public static SqliteConnection OpenForInspection(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ToString());
        try
        {
            connection.Open();
            SQLitePCL.raw.sqlite3_db_config(connection.Handle, NoCheckpointOnClose, 1, out _);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA query_only = 1";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public static ProbeResult Probe(string databasePath, DatabaseCheckLevel? deep, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(databasePath);
        if (!info.Exists || info.Length == 0)
        {
            return ProbeResult.Healthy; // a new library: the migration runner creates it
        }

        try
        {
            using (var stream = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Span<byte> header = stackalloc byte[100];
                var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                if (read < Header.Length || !header[..Header.Length].SequenceEqual(Header))
                {
                    return new(DatabaseFailureKind.Damaged, ["The library file does not start with a SQLite header (it is damaged or not a database)."]);
                }
            }

            using var connection = OpenForInspection(databasePath); // ReadWrite, never ReadWriteCreate: a missing file stays missing

            var findings = new List<string>();
            var pageSize = connection.Scalar<long>(null, "PRAGMA page_size");
            var pageCount = connection.Scalar<long>(null, "PRAGMA page_count");
            var walExists = File.Exists(databasePath + "-wal");
            if (!walExists && pageSize > 0 && pageCount * pageSize > info.Length)
            {
                findings.Add($"The database declares {pageCount} pages of {pageSize} bytes but the file holds only {info.Length} bytes (truncated).");
            }

            // Reads every schema row: fails with SQLITE_CORRUPT when page 1 or the schema tree is damaged.
            connection.Scalar<long>(null, "SELECT count(*) FROM sqlite_master");

            if (deep is { } level)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pragma = level == DatabaseCheckLevel.Full ? "integrity_check" : "quick_check";
                using var command = connection.CreateCommand();
                command.CommandText = $"PRAGMA {pragma}({MaxFindings})";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var line = reader.GetString(0);
                    if (!string.Equals(line, "ok", StringComparison.Ordinal))
                    {
                        findings.Add(pragma + ": " + line);
                    }
                }
            }

            return findings.Count == 0 ? ProbeResult.Healthy : new(DatabaseFailureKind.Damaged, findings);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            // SQLITE_CORRUPT / SQLITE_NOTADB: the file itself is damaged.
            return new(DatabaseFailureKind.Damaged, [$"SQLite reports the file as damaged (error {ex.SqliteErrorCode}): {ex.Message}"]);
        }
        catch (SqliteException ex)
        {
            // SQLITE_BUSY (5), SQLITE_LOCKED (6), SQLITE_IOERR (10), SQLITE_CANTOPEN (14): worth a short retry.
            return new(DatabaseFailureKind.Storage, [$"The library database could not be read (SQLite error {ex.SqliteErrorCode}, extended {ex.SqliteExtendedErrorCode}): {ex.Message}"])
            {
                Transient = ex.SqliteErrorCode is 5 or 6 or 10 or 14,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(DatabaseFailureKind.Storage, ["The library database could not be read: " + ex.Message])
            {
                Transient = ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33, // sharing / lock violation
            };
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}

/// <summary>
/// Phase 10: small JSON records next to the database, outside it (the database is never written to record its own damage).
/// <c>session.json</c> exists while ArchiveX has the library open; finding it at start means the previous session ended
/// unexpectedly. <c>database-health.json</c> holds a <see cref="DatabaseDamageRecord"/>.
/// </summary>
internal static class LibraryMarkers
{
    public const string SessionName = "session.json";
    public const string DamageName = "database-health.json";
    private const long MaxBytes = 256 * 1024;

    private sealed record SessionRecord(DateTimeOffset StartedUtc, int ProcessId, string? AppVersion);

    public static string LibraryDirectory(IAppPaths paths) => Path.GetDirectoryName(Path.GetFullPath(paths.DatabaseFile))!;

    public static bool SessionMarkerExists(IAppPaths paths) => File.Exists(Path.Combine(LibraryDirectory(paths), SessionName));

    public static void WriteSessionMarker(IAppPaths paths, DateTimeOffset now, string? appVersion) =>
        WriteJson(paths, SessionName, new SessionRecord(now, Environment.ProcessId, appVersion));

    public static void DeleteSessionMarker(IAppPaths paths) => Delete(paths, SessionName);

    public static DatabaseDamageRecord? ReadDamage(IAppPaths paths) => ReadJson<DatabaseDamageRecord>(Path.Combine(LibraryDirectory(paths), DamageName));

    public static void WriteDamage(IAppPaths paths, DatabaseDamageRecord record) =>
        WriteJson(paths, DamageName, record with { Findings = record.Findings.Take(20).Select(f => f.Length > 500 ? f[..500] : f).ToArray() });

    public static void DeleteDamage(IAppPaths paths) => Delete(paths, DamageName);

    /// <summary>Writes <paramref name="name"/> in <c>library\</c> through the pinned folder (temporary name, flush, rename).</summary>
    internal static void WriteJson<T>(IAppPaths paths, string name, T value)
    {
        using var folder = OpenLibrary(paths);
        var temp = name + ".tmp";
        folder.DeleteFile(temp);
        using (var stream = folder.CreateNew(temp))
        {
            JsonSerializer.Serialize(stream, value, JobJson.Options);
            stream.Flush(flushToDisk: true);
        }

        folder.MoveFile(temp, folder, name, replace: true);
    }

    internal static OwnedDirectory OpenLibrary(IAppPaths paths)
    {
        var (anchor, relative) = DatabaseRestorer.Anchor(paths, LibraryDirectory(paths));
        return OwnedDirectory.Open(anchor, relative, create: true);
    }

    internal static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JobJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static void Delete(IAppPaths paths, string name)
    {
        try
        {
            using var folder = OpenLibrary(paths);
            folder.DeleteFile(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stale marker only causes an extra check at the next start.
        }
    }
}
