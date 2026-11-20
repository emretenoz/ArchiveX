using ArchiveX.Domain.Automation;

namespace ArchiveX.Domain.Tests;

/// <summary>Phase 14 scheduled scans (ADR-116): next occurrences across daylight-saving changes, clock jumps, edits and downtime.</summary>
public class ScheduleCalculatorTests
{
    /// <summary>A fixed zone with EU rules (last Sunday of March 02:00 → 03:00, last Sunday of October 03:00 → 02:00) and UTC+1.</summary>
    private static readonly TimeZoneInfo Europe = TimeZoneInfo.CreateCustomTimeZone("Test/Europe", TimeSpan.FromHours(1), "Test Europe", "Test Europe",
        "Test Europe Summer",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2000, 1, 1), new DateTime(2099, 12, 31), TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday)),
        ]);

    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.CreateCustomTimeZone("Test/Istanbul", TimeSpan.FromHours(3), "Test Istanbul", "Test Istanbul");

    private static ScanSchedule Daily(int minutes, DateTimeOffset modified, DateTimeOffset? last = null) => new()
    {
        Id = Guid.NewGuid(),
        Kind = ScanScheduleKind.Daily,
        TimeOfDayMinutes = minutes,
        IsEnabled = true,
        CreatedUtc = modified,
        ModifiedUtc = modified,
        LastRunUtc = last,
    };

    [Fact]
    public void Interval_counts_elapsed_time_from_the_last_run()
    {
        var t0 = new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero); // the night Europe springs forward
        var s = new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.Interval, IntervalMinutes = 120, IsEnabled = true, ModifiedUtc = t0 };

        Assert.Equal(t0.AddHours(2), ScheduleCalculator.NextDue(s, t0, Europe)); // UTC based: DST does not shift it
        Assert.Equal(t0.AddHours(5), ScheduleCalculator.NextDue(s with { LastRunUtc = t0.AddHours(3) }, t0.AddHours(3), Europe));
    }

    [Fact]
    public void Daily_runs_at_local_time_and_never_immediately_after_an_edit()
    {
        var created = new DateTimeOffset(2026, 6, 1, 7, 0, 0, TimeSpan.Zero); // 09:00 summer time in Europe
        var s = Daily(8 * 60, created); // 08:00 local has passed today: tomorrow

        Assert.Equal(new DateTimeOffset(2026, 6, 2, 6, 0, 0, TimeSpan.Zero), ScheduleCalculator.NextDue(s, created, Europe));
        Assert.False(ScheduleCalculator.IsDue(s, created, Europe));
    }

    [Fact]
    public void A_skipped_local_time_runs_right_after_the_spring_forward_gap()
    {
        var before = new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.Zero);
        var s = Daily(2 * 60 + 30, before); // 02:30 does not exist on 2026-03-29 in Europe

        var due = ScheduleCalculator.NextDue(s, before, Europe)!.Value;

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), due); // 03:00 local summer time
        Assert.Equal(new DateTime(2026, 3, 29, 3, 0, 0), TimeZoneInfo.ConvertTime(due, Europe).DateTime);
    }

    [Fact]
    public void A_repeated_local_time_runs_once_at_its_first_occurrence()
    {
        var before = new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);
        var s = Daily(2 * 60 + 30, before); // 02:30 happens twice on 2026-10-25

        var due = ScheduleCalculator.NextDue(s, before, Europe)!.Value;
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), due); // 02:30 summer time (UTC+2)

        // After that run, the second 02:30 (an hour later) is not another occurrence: next is the following day.
        var next = ScheduleCalculator.NextDue(s with { LastRunUtc = due }, due.AddMinutes(1), Europe)!.Value;
        Assert.Equal(new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void Weekly_uses_only_the_selected_days()
    {
        var monday = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero); // Monday
        var s = new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.Weekly, TimeOfDayMinutes = 9 * 60, Days = ScheduleDays.Thursday | ScheduleDays.Sunday, IsEnabled = true, ModifiedUtc = monday };

        Assert.Equal(new DateTimeOffset(2026, 11, 19, 6, 0, 0, TimeSpan.Zero), ScheduleCalculator.NextDue(s, monday, Istanbul)); // Thursday 09:00 +03
        Assert.Throws<ArgumentException>(() => (s with { Days = ScheduleDays.None }).Validate());
    }

    [Fact]
    public void Missed_occurrences_while_closed_run_once()
    {
        var last = new DateTimeOffset(2026, 11, 1, 6, 0, 0, TimeSpan.Zero);
        var s = Daily(9 * 60, last.AddDays(-30), last);
        var tenDaysLater = last.AddDays(10);

        Assert.True(ScheduleCalculator.IsDue(s, tenDaysLater, Istanbul));
        var afterRun = s with { LastRunUtc = tenDaysLater };
        Assert.False(ScheduleCalculator.IsDue(afterRun, tenDaysLater.AddMinutes(1), Istanbul)); // one run covers the backlog
        Assert.Equal(new DateTimeOffset(2026, 11, 12, 6, 0, 0, TimeSpan.Zero), ScheduleCalculator.NextDue(afterRun, tenDaysLater, Istanbul));
    }

    [Fact]
    public void A_clock_moved_backwards_does_not_postpone_the_schedule()
    {
        var last = new DateTimeOffset(2026, 11, 20, 6, 0, 0, TimeSpan.Zero);
        var s = new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.Interval, IntervalMinutes = 60, IsEnabled = true, ModifiedUtc = last.AddDays(-1), LastRunUtc = last };
        var now = last.AddDays(-3); // clock set back three days

        Assert.Equal(now.AddHours(1), ScheduleCalculator.NextDue(s, now, Istanbul));
        var daily = Daily(9 * 60, last.AddDays(-5), last);
        Assert.True(ScheduleCalculator.NextDue(daily, now, Istanbul) - now <= TimeSpan.FromDays(1));
    }

    [Fact]
    public void A_clock_moved_forwards_makes_one_occurrence_due()
    {
        var last = new DateTimeOffset(2026, 11, 20, 6, 0, 0, TimeSpan.Zero);
        var s = new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.Interval, IntervalMinutes = 60, IsEnabled = true, ModifiedUtc = last, LastRunUtc = last };
        var jumped = last.AddDays(2);

        Assert.True(ScheduleCalculator.IsDue(s, jumped, Istanbul));
        Assert.False(ScheduleCalculator.IsDue(s with { LastRunUtc = jumped }, jumped, Istanbul));
    }

    [Fact]
    public void A_time_zone_change_moves_daily_schedules_to_the_new_local_time()
    {
        var modified = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var s = Daily(9 * 60, modified);

        Assert.Equal(new DateTimeOffset(2026, 11, 21, 6, 0, 0, TimeSpan.Zero), ScheduleCalculator.NextDue(s, modified, Istanbul));
        Assert.Equal(new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero), ScheduleCalculator.NextDue(s, modified, Europe)); // winter: UTC+1
    }

    [Fact]
    public void Disabled_and_startup_schedules_have_no_due_time()
    {
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        Assert.Null(ScheduleCalculator.NextDue(Daily(60, now) with { IsEnabled = false }, now, Istanbul));
        Assert.Null(ScheduleCalculator.NextDue(new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.AtStartup, IsEnabled = true }, now, Istanbul));
    }

    [Fact]
    public void Validation_limits_intervals_and_times()
    {
        var ok = new ScanSchedule { Id = Guid.NewGuid(), Kind = ScanScheduleKind.Interval, IntervalMinutes = 15 };
        ok.Validate();
        Assert.Throws<ArgumentException>(() => (ok with { IntervalMinutes = 14 }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { IntervalMinutes = 7 * 24 * 60 + 1 }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Kind = ScanScheduleKind.Daily, TimeOfDayMinutes = 1440 }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { Kind = (ScanScheduleKind)9 }).Validate());
        Assert.Throws<ArgumentException>(() => (ok with { SourceId = Guid.Empty }).Validate());
    }
}
