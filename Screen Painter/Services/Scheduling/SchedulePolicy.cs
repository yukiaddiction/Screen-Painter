using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Pure, platform-agnostic scheduling rules. No MAUI / Android dependencies so the logic
/// can be unit-tested deterministically.
/// </summary>
public static class SchedulePolicy
{
    /// <summary>
    /// Returns true when <paramref name="current"/> falls inside the [start, end] window.
    /// Supports overnight windows that wrap past midnight (e.g. 22:00–06:00).
    /// </summary>
    public static bool IsTimeWithinSchedule(TimeSpan current, TimeSpan start, TimeSpan end)
    {
        return start <= end ? current >= start && current <= end : current >= start || current <= end;
    }

    /// <summary>
    /// Returns true when a collection's schedule is active at <paramref name="localNow"/>.
    ///
    /// <para>
    /// The selected days are the days the window <b>starts</b> on. A 22:00–06:00 window selected
    /// for Monday is running at 03:00 on Tuesday, because that is Monday night; comparing the
    /// current day there would switch the collection off halfway through its own window.
    /// </para>
    ///
    /// <para>
    /// An empty or missing day list means every day. A disabled schedule is always active, which is
    /// what the callers relied on before this rule existed.
    /// </para>
    /// </summary>
    public static bool IsWithinSchedule(
        bool isScheduleEnabled,
        IReadOnlyList<DayOfWeek>? days,
        TimeSpan start,
        TimeSpan end,
        DateTime localNow)
    {
        if (!isScheduleEnabled)
            return true;

        bool everyDay = days is null || days.Count == 0;
        TimeSpan time = localNow.TimeOfDay;

        if (start <= end)
            return time >= start && time <= end && (everyDay || days!.Contains(localNow.DayOfWeek));

        // Overnight window: the evening half belongs to today, the small-hours half to last night.
        if (time >= start)
            return everyDay || days!.Contains(localNow.DayOfWeek);

        if (time <= end)
            return everyDay || days!.Contains(PreviousDay(localNow.DayOfWeek));

        return false;
    }

    private static DayOfWeek PreviousDay(DayOfWeek day) => (DayOfWeek)(((int)day + 6) % 7);

    /// <summary>
    /// Returns true when the timer interval has elapsed since <paramref name="last"/>,
    /// or when there is no prior rotation. Interval is clamped to a minimum of 1 minute.
    /// </summary>
    public static bool ShouldRotateTimer(DateTime? last, int intervalMinutes, DateTime now)
    {
        if (last is null)
            return true;

        int interval = intervalMinutes < 1 ? 1 : intervalMinutes;
        return now - last.Value >= TimeSpan.FromMinutes(interval);
    }
}
