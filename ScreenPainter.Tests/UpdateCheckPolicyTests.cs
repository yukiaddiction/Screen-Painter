using System;
using Screen_Painter.Services;

namespace ScreenPainter.Tests;

/// <summary>
/// The cooldown bookkeeping of the update check. The defect: a manual check wrote the persisted
/// automatic-check stamp, so the automatic check then skipped the following day entirely.
/// </summary>
public class UpdateCheckPolicyTests
{
    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AutoCheck_RunsOnceADay()
    {
        Assert.True(UpdateCheckPolicy.ShouldCheck(false, Now, Now.AddHours(-25), DateTime.MinValue));
        Assert.False(UpdateCheckPolicy.ShouldCheck(false, Now, Now.AddHours(-23), DateTime.MinValue));
    }

    [Fact]
    public void ManualCheck_UsesItsOwnShortCooldown()
    {
        Assert.True(UpdateCheckPolicy.ShouldCheck(true, Now, Now, Now.AddMinutes(-6)));
        Assert.False(UpdateCheckPolicy.ShouldCheck(true, Now, Now, Now.AddMinutes(-1)));
    }

    [Fact]
    public void ManualCheck_IsNotBlockedByTheAutoCooldown()
    {
        // An automatic check five minutes ago must not stop the user from asking now.
        Assert.True(UpdateCheckPolicy.ShouldCheck(true, Now, Now.AddMinutes(-5), DateTime.MinValue));
    }

    [Fact]
    public void OnlyAnAutomaticCheck_StampsTheAutoCooldown()
    {
        Assert.True(UpdateCheckPolicy.ShouldStampAutoCheck(false));
        Assert.False(UpdateCheckPolicy.ShouldStampAutoCheck(true));
    }
}
