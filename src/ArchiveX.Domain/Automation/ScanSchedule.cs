using System.Globalization;

namespace ArchiveX.Domain.Automation;

/// <summary>How a scheduled scan repeats. Values are persisted.</summary>
public enum ScanScheduleKind
{
    /// <summary>Every <see cref="ScanSchedule.IntervalMinutes"/> minutes of elapsed (UTC) time.</summary>
    Interval = 0,

    /// <summary>Every day at <see cref="ScanSchedule.TimeOfDayMinutes"/> local wall-clock time.</summary>
    Daily = 1,

    /// <summary>On the days in <see cref="ScanSchedule.Days"/> at <see cref="ScanSchedule.TimeOfDayMinutes"/> local time.</summary>
    Weekly = 2,

    /// <summary>Once each time ArchiveX starts (shortly after start-up).</summary>
    AtStartup = 3,
}

/// <summary>Days of a weekly schedule (bit <c>1 &lt;&lt; (int)DayOfWeek</c>). Values are persisted.</summary>
[Flags]
public enum ScheduleDays
{
    None = 0,
    Sunday = 1 << 0,
    Monday = 1 << 1,
    Tuesday = 1 << 2,
    Wednesday = 1 << 3,
    Thursday = 1 << 4,
    Friday = 1 << 5,
    Saturday = 1 << 6,
    All = Sunday | Monday | Tuesday | Wednesday | Thursday | Friday | Saturday,
}

/// <summary>
/// A scan of registered folders that ArchiveX starts by itself while it is running (Phase 14, ADR-116). It never runs while
/// ArchiveX is closed: an occurrence missed meanwhile is run once at the next start (coalesced), never once per missed slot.
/// Scans it starts go through the job engine like any other scan: identity checks, offline handling and pause are unchanged.
/// </summary>
public sealed record ScanSchedule
{
    public const int MinIntervalMinutes = 15;
    public const int MaxIntervalMinutes = 7 * 24 * 60;
    public const int MaxSchedules = 32;

    public required Guid Id { get; init; }

    public ScanScheduleKind Kind { get; init; }

    public int IntervalMinutes { get; init; } = 60;

    /// <summary>Minutes after local midnight (Daily, Weekly).</summary>
    public int TimeOfDayMinutes { get; init; }

    public ScheduleDays Days { get; init; } = ScheduleDays.All;

    /// <summary>The folder to scan; null scans every registered folder that is enabled and not removed.</summary>
    public Guid? SourceId { get; init; }

    /// <summary>False by default: a new schedule does nothing until the user enables it.</summary>
    public bool IsEnabled { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>Last edit (or enabling): the anchor for the first occurrence, so editing never fires a run immediately.</summary>
    public DateTimeOffset ModifiedUtc { get; init; }

    public DateTimeOffset? LastRunUtc { get; init; }

    /// <summary>Short machine-readable outcome of the last run ("queued:3", "skipped:offline:1" ...); never a path.</summary>
    public string? LastResult { get; init; }

    public void Validate()
    {
        if (Id == Guid.Empty || !Enum.IsDefined(Kind))
        {
            throw new ArgumentException("Unknown schedule.");
        }

        switch (Kind)
        {
            case ScanScheduleKind.Interval when IntervalMinutes is < MinIntervalMinutes or > MaxIntervalMinutes:
                throw new ArgumentException(string.Create(CultureInfo.InvariantCulture,
                    $"A scan interval is {MinIntervalMinutes} minutes to {MaxIntervalMinutes / 60 / 24} days."));
            case ScanScheduleKind.Daily or ScanScheduleKind.Weekly when TimeOfDayMinutes is < 0 or >= 24 * 60:
                throw new ArgumentException("The time of day is invalid.");
            case ScanScheduleKind.Weekly when (Days & ScheduleDays.All) == ScheduleDays.None || (Days & ~ScheduleDays.All) != 0:
                throw new ArgumentException("A weekly schedule needs at least one day.");
        }

        if (SourceId == Guid.Empty)
        {
            throw new ArgumentException("Unknown folder.");
        }
    }
}

/// <summary>
/// When a schedule is due next (pure; ADR-116). Correctness never depends on an in-memory timer: the next occurrence is always
/// recomputed from the persisted last run (or last edit) and the current clock and time zone, so a restart, a time-zone change
/// or a clock change gives the same answer a running timer would.
/// <list type="bullet">
/// <item>Interval: last run + interval (UTC: daylight-saving changes do not shift it).</item>
/// <item>Daily/Weekly: the first local occurrence strictly after the anchor. A local time skipped by a daylight-saving jump runs
/// at the first valid minute after the jump; a repeated local time (clocks turned back) runs once, at its first occurrence.</item>
/// <item>The anchor is never later than "now": if the clock moved backwards past the last run, the schedule is computed from now
/// instead of waiting for the old future time.</item>
/// <item>A clock moved forwards makes at most one occurrence due (it is run once and the next is computed after it).</item>
/// </list>
/// </summary>
public static class ScheduleCalculator
{
    /// <summary>Next due time in UTC, or null for <see cref="ScanScheduleKind.AtStartup"/> and disabled schedules.</summary>
    public static DateTimeOffset? NextDue(ScanSchedule schedule, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(zone);
        if (!schedule.IsEnabled || schedule.Kind == ScanScheduleKind.AtStartup)
        {
            return null;
        }

        var anchor = schedule.LastRunUtc is { } last && last > schedule.ModifiedUtc ? last : schedule.ModifiedUtc;
        if (anchor > nowUtc)
        {
            anchor = nowUtc;
        }

        return schedule.Kind switch
        {
            ScanScheduleKind.Interval => anchor.AddMinutes(Math.Clamp(schedule.IntervalMinutes, ScanSchedule.MinIntervalMinutes, ScanSchedule.MaxIntervalMinutes)),
            ScanScheduleKind.Daily => NextLocal(anchor, zone, schedule.TimeOfDayMinutes, ScheduleDays.All),
            _ => NextLocal(anchor, zone, schedule.TimeOfDayMinutes, schedule.Days & ScheduleDays.All),
        };
    }

    public static bool IsDue(ScanSchedule schedule, DateTimeOffset nowUtc, TimeZoneInfo zone) =>
        NextDue(schedule, nowUtc, zone) is { } due && due <= nowUtc;

    /// <summary>The first instant after <paramref name="afterUtc"/> whose local time is <paramref name="minutes"/> on an allowed day.</summary>
    public static DateTimeOffset NextLocal(DateTimeOffset afterUtc, TimeZoneInfo zone, int minutes, ScheduleDays days)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (days == ScheduleDays.None)
        {
            throw new ArgumentException("No day is allowed.", nameof(days));
        }

        var localDate = TimeZoneInfo.ConvertTime(afterUtc, zone).Date;
        for (var d = -1; d <= 8; d++)
        {
            var date = localDate.AddDays(d);
            if ((days & (ScheduleDays)(1 << (int)date.DayOfWeek)) == 0)
            {
                continue;
            }

            var utc = ToUtc(date.AddMinutes(minutes), zone);
            if (utc > afterUtc)
            {
                return utc;
            }
        }

        throw new InvalidOperationException("No occurrence found within a week.");
    }

    /// <summary>Local wall-clock time to UTC: skipped times move to the first valid minute after the gap, repeated ones take the first occurrence.</summary>
    public static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var guard = 0;
        while (zone.IsInvalidTime(local) && guard++ < 24 * 60)
        {
            local = local.AddMinutes(1);
        }

        if (zone.IsAmbiguousTime(local))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(local);
            var first = offsets.Max(); // the larger offset is the earlier instant (before the clocks went back)
            return new DateTimeOffset(local, first).ToUniversalTime();
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }
}
