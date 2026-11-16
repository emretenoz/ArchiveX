namespace ArchiveX.Application.Persistence;

public enum DatabaseState
{
    NotInitialized = 0,
    Ready = 1,
    Failed = 2,
}

public sealed record DatabaseIntegrityReport(bool IsHealthy, IReadOnlyList<string> Problems);

/// <summary>Lifecycle of the library database: creation, migrations, integrity and backups.</summary>
public interface ILibraryDatabase
{
    DatabaseState State { get; }

    /// <summary>Human-readable reason when <see cref="State"/> is <see cref="DatabaseState.Failed"/>.</summary>
    string? FailureReason { get; }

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
