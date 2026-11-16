using System.Text.Json;
using ArchiveX.Application.Abstractions;
using ArchiveX.Application.Activity;
using ArchiveX.Domain.Jobs;
using ArchiveX.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Infrastructure.Catalog;

/// <summary>Writes activity rows inside an existing transaction (so history commits together with the change it describes).</summary>
internal static class ActivityWriter
{
    private sealed record Details(IReadOnlyList<string>? Args, string? Error);

    public static long Insert(SqliteConnection c, SqliteTransaction tx, IClock clock, NewActivity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentException.ThrowIfNullOrWhiteSpace(activity.Kind);
        var args = activity.Arguments.Take(ActivityLimits.MaxArguments)
            .Select(a => ActivityLimits.Truncate(a, ActivityLimits.MaxArgumentLength)).ToArray();
        var error = string.IsNullOrEmpty(activity.ErrorDetails) ? null : ActivityLimits.Truncate(activity.ErrorDetails, ActivityLimits.MaxErrorLength);
        var details = args.Length == 0 && error is null ? null : JsonSerializer.Serialize(new Details(args.Length == 0 ? null : args, error));
        c.Execute(tx, """
            INSERT INTO ActivityLog (occurred_utc, kind, item_id, message, details_json, category, result, job_id)
            VALUES ($t, $kind, $item, $message, $details, $category, $result, $job)
            """,
            ("$t", clock.UtcNow.ToDb()), ("$kind", ActivityLimits.Truncate(activity.Kind, 100)), ("$item", activity.ItemId?.ToDb()),
            ("$message", ActivityLimits.Truncate(activity.Message, ActivityLimits.MaxMessageLength)), ("$details", details),
            ("$category", (int)activity.Category), ("$result", (int)activity.Result), ("$job", activity.JobId?.ToDb()));
        return c.Scalar<long>(tx, "SELECT last_insert_rowid()");
    }

    public static (IReadOnlyList<string> Args, string? Error) ReadDetails(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return ([], null);
        }

        try
        {
            var d = JsonSerializer.Deserialize<Details>(json);
            return (d?.Args ?? [], d?.Error);
        }
        catch (JsonException)
        {
            return ([], null); // Unknown or damaged details are ignored; the message is still shown.
        }
    }
}

public sealed class SqliteActivityLog : IActivityLog
{
    private readonly SqliteExecutor _db;
    private readonly IClock _clock;

    public SqliteActivityLog(SqliteExecutor db, IClock clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public Task<long> RecordAsync(NewActivity activity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activity);
        return _db.WriteAsync((c, tx) => ActivityWriter.Insert(c, tx, _clock, activity), cancellationToken);
    }

    public Task<ActivityPage> QueryAsync(ActivityQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.FromUtc is { } from && query.ToUtc is { } to && from > to)
        {
            throw new ArgumentException("The start of the range is after its end.", nameof(query));
        }

        var limit = Math.Clamp(query.Limit, 1, 500);
        return _db.ReadAsync(
            c =>
            {
                var list = new List<ActivityEntry>(limit);
                using var command = c.Command(null, """
                    SELECT id, occurred_utc, category, result, kind, message, item_id, job_id, details_json
                    FROM ActivityLog
                    WHERE ($before IS NULL OR id < $before)
                      AND ($category IS NULL OR category = $category)
                      AND ($result IS NULL OR result = $result)
                      AND ($from IS NULL OR occurred_utc >= $from)
                      AND ($to IS NULL OR occurred_utc <= $to)
                      AND ($job IS NULL OR job_id = $job)
                    ORDER BY id DESC
                    LIMIT $limit
                    """,
                    ("$before", query.BeforeId), ("$category", query.Category is { } cat ? (int)cat : null),
                    ("$result", query.Result is { } res ? (int)res : null), ("$from", query.FromUtc?.ToDb()), ("$to", query.ToUtc?.ToDb()),
                    ("$job", query.JobId?.ToDb()), ("$limit", limit + 1));
                using var r = command.ExecuteReader();
                var more = false;
                while (r.Read())
                {
                    if (list.Count == limit)
                    {
                        more = true;
                        break;
                    }

                    var (args, error) = ActivityWriter.ReadDetails(r.GetNullableString(8));
                    list.Add(new ActivityEntry(
                        r.GetInt64(0),
                        r.GetInt64(1).ToTime(),
                        Enum.IsDefined((ActivityCategory)r.GetInt32(2)) ? (ActivityCategory)r.GetInt32(2) : ActivityCategory.Other,
                        Enum.IsDefined((ActivityResult)r.GetInt32(3)) ? (ActivityResult)r.GetInt32(3) : ActivityResult.Info,
                        r.GetString(4),
                        r.GetString(5),
                        Guid.TryParseExact(r.GetNullableString(6), "D", out var item) ? item : null,
                        Guid.TryParseExact(r.GetNullableString(7), "D", out var job) ? job : null,
                        args,
                        error));
                }

                return new ActivityPage(list, more ? list[^1].Id : null);
            },
            cancellationToken);
    }
}
