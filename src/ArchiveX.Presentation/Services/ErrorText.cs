using System.Data.Common;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Jobs;
using ArchiveX.Application.Persistence;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Security;
using ArchiveX.Application.Storage;

namespace ArchiveX.App.Services;

/// <summary>What kind of failure the user is told about (Phase 11). Details stay in the log.</summary>
public enum ErrorKind
{
    Unexpected = 0,
    DiskFull,
    AccessDenied,
    Missing,
    Disconnected,
    InUse,
    PathTooLong,
    UnsafePath,
    DatabaseBusy,
    DatabaseCorrupt,
    DatabaseUnavailable,
    Conflict,
    NotFound,
    Cancelled,

    /// <summary>A domain error whose own message was written for the user (catalog rules, import and preview reasons).</summary>
    Domain,
}

/// <summary>
/// Maps exceptions to localized, user-facing messages (Phase 11 workstream 4). Page handlers used to show
/// <see cref="Exception.Message"/> as it came from the OS or SQLite ("SQLite Error 13: 'database or disk is full'"), in English
/// and with internal detail. The mapping is by exception type and Win32/SQLite code; the raw message is kept only for domain
/// exceptions, whose messages are authored for display. Nothing here logs: callers log the exception with its details.
/// </summary>
public static class ErrorText
{
    // Win32 error codes carried in IOException.HResult (0x8007xxxx).
    private const int ErrorSharingViolation = 0x20;
    private const int ErrorLockViolation = 0x21;
    private const int ErrorHandleDiskFull = 0x27;
    private const int ErrorNotReady = 0x15;
    private const int ErrorBadNetPath = 0x35;
    private const int ErrorDevNotExist = 0x37;
    private const int ErrorNetNameDeleted = 0x40;
    private const int ErrorDiskFull = 0x70;
    private const int ErrorBadNetName = 0x43;

    /// <summary>
    /// Failures of a file, database or job operation that a view model reports and survives. Anything else is a defect and is
    /// left to the application-level handler. Includes <see cref="IOException"/> because <see cref="DatabaseFullException"/>
    /// is one (audit AUD-006).
    /// </summary>
    public static bool IsOperational(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or DbException or InvalidOperationException or CatalogException
            or ImportException or PreviewException or JobFailedException or ArgumentException or FormatException
            or DatabaseSchemaException or OperationCanceledException;

    public static ErrorKind Classify(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        switch (ex)
        {
            case OperationCanceledException:
                return ErrorKind.Cancelled;
            case DatabaseFullException:
                return ErrorKind.DiskFull;
            case UnsafePathException:
                return ErrorKind.UnsafePath;
            case UnauthorizedAccessException:
                return ErrorKind.AccessDenied;
            case FileNotFoundException or DirectoryNotFoundException:
                return ErrorKind.Missing;
            case DriveNotFoundException:
                return ErrorKind.Disconnected;
            case PathTooLongException:
                return ErrorKind.PathTooLong;
            case CatalogNotFoundException:
                return ErrorKind.NotFound;
            case CatalogConflictException:
                return ErrorKind.Conflict;
            case ArchiveX.Storage.Integrity.VaultUnavailableException:
                return ErrorKind.Disconnected;
            case ObjectDisposedException:
                return ErrorKind.Unexpected;
            case CatalogException or ImportException or PreviewException or JobFailedException or InvalidOperationException or ArgumentException or FormatException:
                return ErrorKind.Domain;
            case DatabaseSchemaException:
                return ErrorKind.DatabaseUnavailable;
            case DbException db:
                return ClassifySqlite(SqliteCode(db));
            case IOException io:
                return ClassifyWin32(io.HResult & 0xFFFF, (io.HResult & 0xFFFF0000) == 0x80070000);
            default:
                return ErrorKind.Unexpected;
        }
    }

    /// <summary>A localized sentence for the user. <paramref name="fallbackKey"/> names the operation for unexpected errors.</summary>
    public static string Describe(Exception ex, ILocalizer l, string? fallbackKey = null)
    {
        ArgumentNullException.ThrowIfNull(l);
        var kind = Classify(ex);
        return kind switch
        {
            ErrorKind.Domain => DomainText.Localize(DomainText.MessageOf(ex), l), // CHECK2-015

            // RA-01 (final re-audit): a catalog conflict's message is written for the user and names what conflicts and what to do
            // (for example the removed folder in the way and how to bring it back); the generic sentence hid exactly that.
            ErrorKind.Conflict when ex is CatalogConflictException && !string.IsNullOrWhiteSpace(ex.Message) => DomainText.Localize(DomainText.MessageOf(ex), l),
            ErrorKind.Unexpected when fallbackKey is not null => l.GetString(fallbackKey),
            ErrorKind.Unexpected => l.Format("Error_UnexpectedDetail", ex.Message),
            _ => l.GetString("Error_" + kind),
        };
    }

    /// <summary>SQLite result code (Presentation does not reference Microsoft.Data.Sqlite, so the property is read by name).</summary>
    private static int SqliteCode(DbException db) =>
        db.GetType().GetProperty("SqliteErrorCode")?.GetValue(db) is int code ? code : db.ErrorCode;

    private static ErrorKind ClassifySqlite(int code) => (code & 0xFF) switch
    {
        5 or 6 => ErrorKind.DatabaseBusy,          // SQLITE_BUSY, SQLITE_LOCKED
        11 or 26 => ErrorKind.DatabaseCorrupt,     // SQLITE_CORRUPT, SQLITE_NOTADB
        13 => ErrorKind.DiskFull,                  // SQLITE_FULL
        8 => ErrorKind.AccessDenied,               // SQLITE_READONLY
        _ => ErrorKind.DatabaseUnavailable,
    };

    private static ErrorKind ClassifyWin32(int code, bool isWin32) => !isWin32 ? ErrorKind.Unexpected : code switch
    {
        ErrorDiskFull or ErrorHandleDiskFull => ErrorKind.DiskFull,
        ErrorSharingViolation or ErrorLockViolation => ErrorKind.InUse,
        ErrorNotReady or ErrorBadNetPath or ErrorDevNotExist or ErrorNetNameDeleted or ErrorBadNetName => ErrorKind.Disconnected,
        2 or 3 => ErrorKind.Missing,               // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
        5 => ErrorKind.AccessDenied,
        _ => ErrorKind.Unexpected,
    };
}
