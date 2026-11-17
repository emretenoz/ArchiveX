namespace ArchiveX.Application.Persistence;

public enum DatabaseState
{
    NotInitialized = 0,
    Ready = 1,
    Failed = 2,
}

/// <summary>Phase 10: why the database is not available (drives the explanation and the offered recovery).</summary>
public enum DatabaseFailureKind
{
    None = 0,

    /// <summary>Data written by a newer ArchiveX (ADR-056): not opened, nothing changed.</summary>
    NewerData = 1,

    /// <summary>Schema problems: newer schema, changed migration scripts, gaps, a failed migration, or not an ArchiveX database.</summary>
    Schema = 2,

    /// <summary>The file is damaged (start-up probe or a confirmed earlier finding). Not opened for writing; restore is offered.</summary>
    Damaged = 3,

    /// <summary>The file could not be read or written (access denied, drive missing, disk full).</summary>
    Storage = 4,
}

public sealed record DatabaseIntegrityReport(bool IsHealthy, IReadOnlyList<string> Problems);

/// <summary>Lifecycle of the library database: creation, migrations, integrity and backups.</summary>
public interface ILibraryDatabase
{
    DatabaseState State { get; }

    /// <summary>Human-readable reason when <see cref="State"/> is <see cref="DatabaseState.Failed"/>.</summary>
    string? FailureReason { get; }

    /// <summary>Phase 10: classification of <see cref="FailureReason"/>.</summary>
    DatabaseFailureKind FailureKind => DatabaseFailureKind.None;

    /// <summary>Phase 10: the previous session did not close the library cleanly (crash, kill, power loss).</summary>
    bool PreviousSessionEndedUnexpectedly => false;

    int SchemaVersion { get; }

    /// <summary>
    /// Creates the database if needed and applies pending migrations (after backing up an existing file).
    /// Never modifies a database written by a newer ArchiveX version. Does not throw; inspect <see cref="State"/>.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Runs SQLite integrity and foreign-key checks.</summary>
    Task<DatabaseIntegrityReport> CheckIntegrityAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes a consistent copy of the database using SQLite's online backup. Never overwrites.</summary>
    Task BackupAsync(string destinationPath, CancellationToken cancellationToken = default);

    /// <summary>Phase 10: records a clean shutdown (called after background work stopped).</summary>
    void MarkSessionClosed()
    {
    }
}

/// <summary>The database schema cannot be used safely by this version of ArchiveX.</summary>
public class DatabaseSchemaException : Exception
{
    public DatabaseSchemaException()
    {
    }

    public DatabaseSchemaException(string message)
        : base(message)
    {
    }

    public DatabaseSchemaException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Phase 10: a catalog write failed because the drive holding the library database is full (SQLite <c>SQLITE_FULL</c>). The
/// transaction was rolled back, so the database is unchanged. An <see cref="IOException"/> with the Windows disk-full HRESULT,
/// so it is classified like any other disk-full error (permanent, never retried automatically).
/// </summary>
public sealed class DatabaseFullException : IOException
{
    private const int DiskFullHResult = unchecked((int)0x80070070);

    public DatabaseFullException()
        : this("The library database could not be written because its drive is full. The change was rolled back.")
    {
    }

    public DatabaseFullException(string message)
        : base(message, DiskFullHResult)
    {
    }

    public DatabaseFullException(string message, Exception innerException)
        : base(message, innerException)
    {
        HResult = DiskFullHResult;
    }
}
