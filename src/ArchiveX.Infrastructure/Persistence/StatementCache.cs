using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>
/// Reuses prepared statements while one write transaction runs (Phase 8). Catalog writes issue the same few statements
/// for every item (insert, derived state, search document); Microsoft.Data.Sqlite prepares a statement once per
/// <see cref="SqliteCommand"/>, so a fresh command per call re-parses the SQL each time. Inside
/// <see cref="SqliteExecutor.WriteAsync{T}"/> the helpers <see cref="SqliteHelpers.Execute"/> and
/// <see cref="SqliteHelpers.Scalar{T}"/> take their command from this cache instead.
/// <para>
/// Scope is deliberately narrow: the cache is thread-static, bound to one connection, active only for the synchronous
/// body of one write (which runs on one thread), and every cached command is disposed when the write ends — commit,
/// rollback or exception. Commands that return readers (<see cref="SqliteHelpers.Command"/>) are never cached.
/// </para>
/// </summary>
internal sealed class StatementCache : IDisposable
{
    [ThreadStatic]
    private static StatementCache? s_current;

    private readonly SqliteConnection _connection;
    private readonly StatementCache? _previous;
    private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);
    private bool _disposed;

    private StatementCache(SqliteConnection connection)
    {
        _connection = connection;
        _previous = s_current;
        s_current = this;
    }

    /// <summary>Maximum distinct statements kept per write (more are executed uncached).</summary>
    public const int Capacity = 64;

    public static StatementCache Begin(SqliteConnection connection) => new(connection ?? throw new ArgumentNullException(nameof(connection)));

    /// <summary>Number of statements prepared through the cache (tests).</summary>
    public int Count => _commands.Count;

    /// <summary>
    /// A cached command for <paramref name="sql"/> on <paramref name="connection"/> with fresh parameters, or null when
    /// no cache is active for that connection on this thread.
    /// </summary>
    public static SqliteCommand? Rent(SqliteConnection connection, SqliteTransaction? transaction, string sql, (string Name, object? Value)[] parameters)
    {
        var cache = s_current;
        if (cache is null || cache._disposed || !ReferenceEquals(cache._connection, connection))
        {
            return null;
        }

        if (!cache._commands.TryGetValue(sql, out var command))
        {
            if (cache._commands.Count >= Capacity)
            {
                return null;
            }

            command = connection.CreateCommand();
            command.CommandText = sql;
            cache._commands[sql] = command;
        }

        command.Transaction = transaction;
        command.Parameters.Clear();
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var command in _commands.Values)
        {
            command.Dispose();
        }

        _commands.Clear();
        if (ReferenceEquals(s_current, this))
        {
            s_current = _previous;
        }
    }
}
