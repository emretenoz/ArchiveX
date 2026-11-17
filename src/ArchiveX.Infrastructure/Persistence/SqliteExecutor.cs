using ArchiveX.Application.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Runs database work off the caller's thread (Microsoft.Data.Sqlite's async APIs complete
/// synchronously, so callers on the UI thread would otherwise block). Writes run in an
/// IMMEDIATE transaction that either commits completely or rolls back.
/// Refuses to run until the database has been initialized successfully.
/// </summary>
public sealed class SqliteExecutor
{
    private readonly SqliteConnectionFactory _factory;
    private readonly ILibraryDatabase _database;

    public SqliteExecutor(SqliteConnectionFactory factory, ILibraryDatabase database)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public Task<T> ReadAsync<T>(Func<SqliteConnection, T> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        EnsureReady();
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var connection = _factory.Open();
                if (!cancellationToken.CanBeCanceled)
                {
                    return work(connection);
                }

                // Phase 8: a cancelled read stops inside SQLite (sqlite3_interrupt) instead of running to the end, so an
                // obsolete search or count on a large catalog does not keep a thread and the disk busy. The registration
                // is disposed (waiting for a running callback) before the connection returns to the pool, so an
                // interrupt can never reach a statement of a later user of the same connection.
                var handle = connection.Handle;
                try
                {
                    using (cancellationToken.Register(static h => SQLitePCL.raw.sqlite3_interrupt((SQLitePCL.sqlite3)h!), handle))
                    {
                        return work(connection);
                    }
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == Interrupted && cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("The query was cancelled.", ex, cancellationToken);
                }
            },
            cancellationToken);
    }

    /// <summary>SQLITE_INTERRUPT.</summary>
    private const int Interrupted = 9;

    public Task<T> WriteAsync<T>(Func<SqliteConnection, SqliteTransaction, T> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        EnsureReady();
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var connection = _factory.Open();
                using var transaction = connection.BeginTransaction(deferred: false);
                T result;
                try
                {
                    using (StatementCache.Begin(connection))
                    {
                        result = work(connection, transaction);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    transaction.Commit();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == Full)
                {
                    // Phase 10: the transaction is rolled back (disposed uncommitted); callers see a classified disk-full error.
                    throw new DatabaseFullException("The library database could not be written because its drive is full. The change was rolled back.", ex);
                }

                return result;
            },
            cancellationToken);
    }

    /// <summary>SQLITE_FULL.</summary>
    private const int Full = 13;

    public Task WriteAsync(Action<SqliteConnection, SqliteTransaction> work, CancellationToken cancellationToken) =>
        WriteAsync<bool>(
            (c, t) =>
            {
                work(c, t);
                return true;
            },
            cancellationToken);

    private void EnsureReady()
    {
        if (_database.State != DatabaseState.Ready)
        {
            throw new InvalidOperationException(
                "The library database is not available" + (_database.FailureReason is { } reason ? ": " + reason : "."));
        }
    }
}
