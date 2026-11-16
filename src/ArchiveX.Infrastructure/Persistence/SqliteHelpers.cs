using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Persistence;

/// <summary>Small helpers for parameterized commands and value conversion. SQL text is always constant.</summary>
internal static class SqliteHelpers
{
    // SQLite extended result codes.
    public const int ConstraintUnique = 2067;
    public const int ConstraintPrimaryKey = 1555;
    public const int ConstraintForeignKey = 787;

    public static SqliteCommand Command(this SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public static int Execute(this SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        if (StatementCache.Rent(connection, transaction, sql, parameters) is { } cached)
        {
            return cached.ExecuteNonQuery();
        }

        using var command = connection.Command(transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    public static T? Scalar<T>(this SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        object? value;
        if (StatementCache.Rent(connection, transaction, sql, parameters) is { } cached)
        {
            value = cached.ExecuteScalar();
        }
        else
        {
            using var command = connection.Command(transaction, sql, parameters);
            value = command.ExecuteScalar();
        }

        return value is null or DBNull ? default : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), CultureInfo.InvariantCulture);
    }

    public static bool IsUniqueViolation(this SqliteException ex) =>
        ex.SqliteExtendedErrorCode is ConstraintUnique or ConstraintPrimaryKey;

    public static string ToDb(this Guid id) => id.ToString("D");

    public static Guid ToGuid(this string value) => Guid.ParseExact(value, "D");

    public static long ToDb(this DateTimeOffset time) => time.ToUnixTimeMilliseconds();

    public static DateTimeOffset ToTime(this long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);

    public static string? GetNullableString(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static long? GetNullableInt64(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal);
}
