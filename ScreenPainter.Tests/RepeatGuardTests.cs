using System;
using System.Collections.Generic;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

/// <summary>
/// The recent-repeat rule: a picture returns only after clearing both the rotation and time windows,
/// yet a pool too small for the window must still rotate.
/// </summary>
public class RepeatGuardTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private const int RotationWindow = 5;
    private const int TimeWindowMinutes = 60;
    private const int PoolSize = 10;

    [Fact]
    public void CanApply_NoHistory_Allows()
    {
        Assert.True(RepeatGuard.CanApply(
            new List<ShownImage>(), "k", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_PictureNeverShown_Allows()
    {
        var history = History(Shown("a", rotationsAgo: 0, minutesAgo: 0));

        Assert.True(RepeatGuard.CanApply(history, "b", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_ShownOnPreviousRotation_Blocks()
    {
        var history = History(Shown("a", rotationsAgo: 0, minutesAgo: 0));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_InsideRotationWindow_Blocks()
    {
        // Old enough to clear the time window, so only the rotation window can be blocking.
        var history = History(Shown("a", rotationsAgo: 4, minutesAgo: 600));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_OutsideBothWindows_Allows()
    {
        var history = History(Shown("a", rotationsAgo: 6, minutesAgo: 200));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_OutsideRotationWindowButInsideTimeWindow_Blocks()
    {
        // The screen-wake case: many rotations crowded into a couple of minutes.
        var history = History(Shown("a", rotationsAgo: 9, minutesAgo: 2));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_ExactlyAtRotationWindow_AllowsWhenTimeWindowInactive()
    {
        var history = History(Shown("a", rotationsAgo: 5, minutesAgo: 600));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, 0, PoolSize, Now));
    }

    [Fact]
    public void CanApply_ExactlyAtTimeWindow_AllowsWhenRotationWindowInactive()
    {
        var history = History(Shown("a", rotationsAgo: 0, minutesAgo: 60));

        Assert.True(RepeatGuard.CanApply(history, "a", 0, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_SmallPoolClampsTheWindow()
    {
        // A pool of three cannot honour a window of five, so the window shrinks to two and the wallpaper keeps moving.
        var history = History(Shown("a", rotationsAgo: 2, minutesAgo: 600));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, 0, poolSize: 3, Now));
        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, 0, poolSize: 6, Now));
    }

    [Fact]
    public void CanApply_SinglePicturePool_DisablesRotationWindow()
    {
        // The time window is deliberately cleared too: a lone picture must be allowed to repeat.
        var history = History(Shown("a", rotationsAgo: 0, minutesAgo: 600));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, poolSize: 1, Now));
    }

    [Fact]
    public void CanApply_HistoryShorterThanTheWindow_ClampsToWhatIsRemembered()
    {
        // Callers read one entry past the window; with a trimmed history, treating the oldest
        // remembered entry as "outside the window" would let a picture return immediately.
        var history = History(Shown("a", rotationsAgo: 2, minutesAgo: 600));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, 0, PoolSize, Now));
    }

    [Fact]
    public void CanApply_ShorterHistoryThanTheWindow_KeepsBlockingTheClampedRange()
    {
        var history = History(
            Shown("a", rotationsAgo: 0, minutesAgo: 1),
            Shown("b", rotationsAgo: 1, minutesAgo: 2));

        Assert.False(RepeatGuard.CanApply(history, "b", RotationWindow, 0, PoolSize, Now));
    }

    [Fact]
    public void CanApply_MatchesIgnoringCase()
    {
        var history = History(Shown("ABC123", rotationsAgo: 0, minutesAgo: 0));

        Assert.False(RepeatGuard.CanApply(history, "abc123", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void CanApply_UnknownCandidate_Allows(string? candidate)
    {
        var history = History(Shown("a", rotationsAgo: 0, minutesAgo: 0));

        Assert.True(RepeatGuard.CanApply(history, candidate, RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_UsesTheMostRecentSightingOnly()
    {
        // An older sighting that would clear both windows must not mask the newer one.
        var history = History(
            Shown("a", rotationsAgo: 1, minutesAgo: 90),
            Shown("a", rotationsAgo: 6, minutesAgo: 5000));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void EffectiveRotationWindow_NeverReachesThePoolSize()
    {
        Assert.Equal(4, RepeatGuard.EffectiveRotationWindow(5, 5));
        Assert.Equal(0, RepeatGuard.EffectiveRotationWindow(5, 1));
        Assert.Equal(0, RepeatGuard.EffectiveRotationWindow(0, 10));
        Assert.Equal(5, RepeatGuard.EffectiveRotationWindow(5, 100));
    }

    [Fact]
    public void PickFallback_PrefersTheLeastRecentlyShown()
    {
        var history = History(
            Shown("a", rotationsAgo: 0, minutesAgo: 1),
            Shown("b", rotationsAgo: 1, minutesAgo: 9),
            Shown("c", rotationsAgo: 2, minutesAgo: 5));

        var picked = RepeatGuard.PickFallback(history, new List<string> { "a", "b", "c" }, k => k);

        Assert.Equal("b", picked);
    }

    [Fact]
    public void PickFallback_PrefersAPictureNeverShown()
    {
        var history = History(
            Shown("a", rotationsAgo: 0, minutesAgo: 1),
            Shown("b", rotationsAgo: 1, minutesAgo: 900));

        var picked = RepeatGuard.PickFallback(history, new List<string> { "a", "b", "new" }, k => k);

        Assert.Equal("new", picked);
    }

    [Fact]
    public void PickFallback_EmptyCandidates_ReturnsDefault()
    {
        var picked = RepeatGuard.PickFallback(
            new List<ShownImage>(),
            new List<string>(),
            k => k);

        Assert.Null(picked);
    }

    [Fact]
    public void PickFallback_NoHistory_ReturnsFirstCandidate()
    {
        var picked = RepeatGuard.PickFallback(
            new List<ShownImage>(),
            new List<string> { "x", "y" },
            k => k);

        Assert.Equal("x", picked);
    }

    /// <summary>
    /// Builds a newest-first history where list index means "rotations ago", padding with filler
    /// pictures so each sighting lands at its stated depth.
    /// </summary>
    private static List<ShownImage> History(params PriorSighting[] newestFirst)
    {
        var history = new List<ShownImage>();

        foreach (var prior in newestFirst)
        {
            while (history.Count < prior.RotationsAgo)
            {
                history.Add(new ShownImage(
                    $"filler-{history.Count}",
                    Now.AddMinutes(-prior.MinutesAgo - 1)));
            }

            history.Add(new ShownImage(prior.Key, Now.AddMinutes(-prior.MinutesAgo)));
        }

        return history;
    }

    private static PriorSighting Shown(string key, int rotationsAgo, int minutesAgo)
        => new(key, rotationsAgo, minutesAgo);

    private sealed record PriorSighting(string Key, int RotationsAgo, int MinutesAgo);
}
