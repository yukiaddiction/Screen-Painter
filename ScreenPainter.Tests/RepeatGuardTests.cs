using System;
using System.Collections.Generic;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

/// <summary>
/// The recent-repeat rule: a picture may come back only once it has cleared both the rotation
/// window and the time window, and a pool too small to satisfy the window must still rotate.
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
        // Four rotations back is still inside a window of five. The time age is deliberately long
        // enough that only the rotation window can be the reason.
        var history = History(Shown("a", rotationsAgo: 4, minutesAgo: 600));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_OutsideBothWindows_Allows()
    {
        // Six rotations back and over three hours ago.
        var history = History(Shown("a", rotationsAgo: 6, minutesAgo: 200));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, PoolSize, Now));
    }

    [Fact]
    public void CanApply_OutsideRotationWindowButInsideTimeWindow_Blocks()
    {
        // The screen-wake case: nine rotations crowded into two minutes must still not repeat.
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
        // "No repeat within 5" cannot be honoured by a pool of three, so the window becomes two:
        // the third rotation back is allowed again and the wallpaper keeps moving.
        var history = History(Shown("a", rotationsAgo: 2, minutesAgo: 600));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, 0, poolSize: 3, Now));
        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, 0, poolSize: 6, Now));
    }

    [Fact]
    public void CanApply_SinglePicturePool_DisablesRotationWindow()
    {
        // One picture cannot avoid repeating itself; the time window is the only rule left.
        var history = History(Shown("a", rotationsAgo: 0, minutesAgo: 600));

        Assert.True(RepeatGuard.CanApply(history, "a", RotationWindow, TimeWindowMinutes, poolSize: 1, Now));
    }

    [Fact]
    public void CanApply_HistoryShorterThanTheWindow_ClampsToWhatIsRemembered()
    {
        // Callers read one entry further back than the window. If the file has been trimmed to fewer
        // entries than that, the window must shrink with it: claiming a picture is "five rotations
        // back" when only one rotation is remembered would let it return immediately.
        var history = History(Shown("a", rotationsAgo: 2, minutesAgo: 600));

        Assert.False(RepeatGuard.CanApply(history, "a", RotationWindow, 0, PoolSize, Now));
    }

    [Fact]
    public void CanApply_ShorterHistoryThanTheWindow_KeepsBlockingTheClampedRange()
    {
        // Two remembered rotations with a five-rotation window: a picture at either remembered depth
        // is still blocked, so the shortened window never weakens the rule inside its reach.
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
        // Seen six rotations back — clear on rotations — but also on the previous rotation, which is
        // the sighting that has to decide.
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
    /// Builds a newest-first history. A picture's distance from the front of the list is what
    /// "rotations since shown" counts, so each picture is placed at its stated depth and the gaps
    /// are filled with other pictures — otherwise the indices would not mean rotations at all.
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
