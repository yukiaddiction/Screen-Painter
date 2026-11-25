using System;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

public class SchedulePolicyTests
{
    [Theory]
    [InlineData(9, 0, true)]   // start boundary
    [InlineData(12, 0, true)]  // inside
    [InlineData(17, 0, true)]  // end boundary
    [InlineData(8, 59, false)] // just before
    [InlineData(17, 1, false)] // just after
    [InlineData(3, 0, false)]  // well outside
    public void IsTimeWithinSchedule_NormalWindow(int hour, int minute, bool expected)
    {
        var start = new TimeSpan(9, 0, 0);
        var end = new TimeSpan(17, 0, 0);

        var result = SchedulePolicy.IsTimeWithinSchedule(new TimeSpan(hour, minute, 0), start, end);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(23, 0, true)]  // after start, before midnight
    [InlineData(3, 0, true)]   // after midnight, before end
    [InlineData(6, 0, true)]   // end boundary
    [InlineData(22, 0, true)]  // start boundary
    [InlineData(12, 0, false)] // midday, outside
    [InlineData(7, 0, false)]  // just after end
    public void IsTimeWithinSchedule_OvernightWindow_WrapsMidnight(int hour, int minute, bool expected)
    {
        var start = new TimeSpan(22, 0, 0);
        var end = new TimeSpan(6, 0, 0);

        var result = SchedulePolicy.IsTimeWithinSchedule(new TimeSpan(hour, minute, 0), start, end);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void ShouldRotateTimer_NullLast_ReturnsTrue()
    {
        Assert.True(SchedulePolicy.ShouldRotateTimer(null, 15, DateTime.Now));
    }

    [Fact]
    public void ShouldRotateTimer_BeforeInterval_ReturnsFalse()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        Assert.False(SchedulePolicy.ShouldRotateTimer(now, 15, now.AddMinutes(14)));
    }

    [Fact]
    public void ShouldRotateTimer_AtInterval_ReturnsTrue()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        Assert.True(SchedulePolicy.ShouldRotateTimer(now, 15, now.AddMinutes(15)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ShouldRotateTimer_NonPositiveInterval_ClampsToOneMinute(int interval)
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0);

        Assert.False(SchedulePolicy.ShouldRotateTimer(now, interval, now.AddSeconds(59)));
        Assert.True(SchedulePolicy.ShouldRotateTimer(now, interval, now.AddMinutes(1)));
    }

    // 2026-01-05 is a Monday; hours past 24 roll into the following day.
    private static readonly DateTime Monday = new(2026, 1, 5, 0, 0, 0);

    private static DateTime At(int hours, int minutes) => Monday.AddHours(hours).AddMinutes(minutes);

    private static readonly TimeSpan DayStart = new(9, 0, 0);
    private static readonly TimeSpan DayEnd = new(17, 0, 0);
    private static readonly TimeSpan NightStart = new(22, 0, 0);
    private static readonly TimeSpan NightEnd = new(6, 0, 0);

    [Fact]
    public void IsWithinSchedule_DayWindow_IsActiveOnASelectedDay()
    {
        var days = new[] { DayOfWeek.Monday };

        Assert.True(SchedulePolicy.IsWithinSchedule(true, days, DayStart, DayEnd, At(10, 0)));
        Assert.False(SchedulePolicy.IsWithinSchedule(true, days, DayStart, DayEnd, At(17, 30)));
    }

    [Fact]
    public void IsWithinSchedule_DayWindow_IsOffOnAnUnselectedDay()
    {
        var days = new[] { DayOfWeek.Monday };

        // Tuesday 10:00 is inside the clock range but not a selected day.
        Assert.False(SchedulePolicy.IsWithinSchedule(true, days, DayStart, DayEnd, At(24 + 10, 0)));
    }

    [Fact]
    public void IsWithinSchedule_OvernightWindow_BelongsToTheDayItStartsOn()
    {
        var days = new[] { DayOfWeek.Monday };

        // Monday evening: Monday's window.
        Assert.True(SchedulePolicy.IsWithinSchedule(true, days, NightStart, NightEnd, At(23, 0)));

        // Tuesday 03:00: still Monday night, so the window must stay on. Testing the *current*
        // day here is the defect: it switched the collection off halfway through its own window.
        Assert.True(SchedulePolicy.IsWithinSchedule(true, days, NightStart, NightEnd, At(27, 0)));

        // Tuesday 23:00: that is Tuesday's night, and Tuesday is not selected.
        Assert.False(SchedulePolicy.IsWithinSchedule(true, days, NightStart, NightEnd, At(24 + 23, 0)));
    }

    [Fact]
    public void IsWithinSchedule_OvernightTail_NeedsThePreviousDaySelected()
    {
        var days = new[] { DayOfWeek.Tuesday };

        // Tuesday 03:00 is the tail of Monday night, which was not selected.
        Assert.False(SchedulePolicy.IsWithinSchedule(true, days, NightStart, NightEnd, At(27, 0)));

        // Tuesday 23:00 is Tuesday's own window.
        Assert.True(SchedulePolicy.IsWithinSchedule(true, days, NightStart, NightEnd, At(24 + 23, 0)));
    }

    [Fact]
    public void IsWithinSchedule_DisabledOrEveryDay_IsAlwaysActive()
    {
        Assert.True(SchedulePolicy.IsWithinSchedule(false, new[] { DayOfWeek.Monday }, TimeSpan.Zero, TimeSpan.Zero, At(3, 0)));
        Assert.True(SchedulePolicy.IsWithinSchedule(true, null, DayStart, DayEnd, At(12, 0)));
        Assert.True(SchedulePolicy.IsWithinSchedule(true, Array.Empty<DayOfWeek>(), DayStart, DayEnd, At(12, 0)));
        Assert.False(SchedulePolicy.IsWithinSchedule(true, null, DayStart, DayEnd, At(20, 0)));
    }
}
