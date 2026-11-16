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
                return work(connection);
            },
            cancellationToken);
    }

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
                var result = work(connection, transaction);
                cancellationToken.ThrowIfCancellationRequested();
                transaction.Commit();
                return result;
            },
            cancellationToken);
    }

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
