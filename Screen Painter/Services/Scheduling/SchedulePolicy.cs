using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Scheduling;

/// <summary>Scheduling rules kept free of MAUI/Android so they can be unit-tested.</summary>
public static class SchedulePolicy
{
    /// <summary>Inclusive [start, end]; when start > end the window wraps past midnight (e.g. 22:00-06:00).</summary>
    public static bool IsTimeWithinSchedule(TimeSpan current, TimeSpan start, TimeSpan end)
    {
        return start <= end ? current >= start && current <= end : current >= start || current <= end;
    }

    /// <summary>
    /// Selected days are the days the window starts on, so a 22:00-06:00 Monday window still runs at
    /// 03:00 Tuesday. A disabled schedule is always active; an empty day list means every day.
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

        // Overnight window: the evening half belongs to today, the small hours to yesterday's window.
        if (time >= start)
            return everyDay || days!.Contains(localNow.DayOfWeek);

        if (time <= end)
            return everyDay || days!.Contains(PreviousDay(localNow.DayOfWeek));

        return false;
    }

    // +6 mod 7 is -1 without going negative: Sunday (0) wraps to Saturday (6).
    private static DayOfWeek PreviousDay(DayOfWeek day) => (DayOfWeek)(((int)day + 6) % 7);

    /// <summary>True when never rotated; intervals below 1 minute are treated as 1.</summary>
    public static bool ShouldRotateTimer(DateTime? last, int intervalMinutes, DateTime now)
    {
        if (last is null)
            return true;

        int interval = intervalMinutes < 1 ? 1 : intervalMinutes;
        return now - last.Value >= TimeSpan.FromMinutes(interval);
    }
}
