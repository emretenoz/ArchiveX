using ArchiveX.Domain.Jobs;

namespace ArchiveX.Application.Activity;

/// <summary>
/// A new activity record. <see cref="Message"/> is a short English fallback; the UI shows a localized text for
/// <see cref="Kind"/> when it has one, filled from <see cref="Arguments"/>. Never put file contents, credentials
/// or tokens in any field.
/// </summary>
public sealed record NewActivity(ActivityCategory Category, ActivityResult Result, string Kind, string Message)
{
    public Guid? ItemId { get; init; }

    public Guid? JobId { get; init; }

    /// <summary>Values for the localized message template, in order.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Optional error details (exception message, code). Paths are allowed; contents are not.</summary>
    public string? ErrorDetails { get; init; }
}

public sealed record ActivityEntry(
    long Id,
    DateTimeOffset OccurredUtc,
    ActivityCategory Category,
    ActivityResult Result,
    string Kind,
    string Message,
    Guid? ItemId,
    Guid? JobId,
    IReadOnlyList<string> Arguments,
    string? ErrorDetails);

public sealed record ActivityQuery
{
    public ActivityCategory? Category { get; init; }

    public ActivityResult? Result { get; init; }

    public DateTimeOffset? FromUtc { get; init; }

    public DateTimeOffset? ToUtc { get; init; }

    public Guid? JobId { get; init; }

    /// <summary>Keyset cursor: only records older than this id (from <see cref="ActivityPage.NextBeforeId"/>).</summary>
    public long? BeforeId { get; init; }

    public int Limit { get; init; } = 100;
}

public sealed record ActivityPage(IReadOnlyList<ActivityEntry> Entries, long? NextBeforeId);

/// <summary>Persistent, chronological history of meaningful operations (<c>ActivityLog</c>).</summary>
public interface IActivityLog
{
    Task<long> RecordAsync(NewActivity activity, CancellationToken cancellationToken = default);

    /// <summary>Newest first, keyset paginated (1–500 per page).</summary>
    Task<ActivityPage> QueryAsync(ActivityQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Limits applied to every activity record before it is stored.</summary>
public static class ActivityLimits
{
    public const int MaxMessageLength = 1000;
    public const int MaxArgumentLength = 400;
    public const int MaxArguments = 8;
    public const int MaxErrorLength = 2000;

    public static string Truncate(string? value, int max) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= max ? value : value[..(max - 1)] + "…";
}
