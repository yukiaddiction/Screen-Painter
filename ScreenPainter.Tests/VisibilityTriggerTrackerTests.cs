using System.Collections.Generic;
using Screen_Painter.Models;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

public class VisibilityTriggerTrackerTests
{
    private static readonly HashSet<string> Launchers = new(System.StringComparer.OrdinalIgnoreCase)
    {
        "com.google.android.apps.nexuslauncher"
    };

    [Fact]
    public void ScreenOnWhileLocked_RevealsLockOnly_AndUnlockHidesLock()
    {
        var tracker = new VisibilityTriggerTracker();
        tracker.Initialize(screenOn: false, keyguardLocked: true, isLauncherForeground: true);

        var wake = tracker.OnScreenOn(keyguardLocked: true);
        Assert.Equal(OnVisibleMode.Reveal, wake.LockAction);
        Assert.Equal(OnVisibleMode.None, wake.HomeAction);

        var unlock = tracker.OnUserPresent(isLauncherForegroundNow: true);
        Assert.Equal(OnVisibleMode.Hide, unlock.LockAction);
        Assert.Equal(OnVisibleMode.Reveal, unlock.HomeAction);
    }

    [Fact]
    public void UnlockingDirectlyIntoAnApp_DoesNotTriggerHomeRevealOrFalseHide()
    {
        var tracker = new VisibilityTriggerTracker();
        tracker.Initialize(screenOn: false, keyguardLocked: true, isLauncherForeground: false);

        tracker.OnScreenOn(keyguardLocked: true);
        var unlockIntoChrome = tracker.OnUserPresent(isLauncherForegroundNow: false);
        Assert.Equal(OnVisibleMode.Hide, unlockIntoChrome.LockAction);
        Assert.Equal(OnVisibleMode.None, unlockIntoChrome.HomeAction);

        // Next UsageEvents poll sees Chrome in foreground: must stay None (no spurious Hide).
        var poll = tracker.OnForegroundPackage("com.android.chrome", Launchers);
        Assert.Equal(OnVisibleMode.None, poll.HomeAction);
        Assert.Equal(OnVisibleMode.None, poll.LockAction);

        // Returning to launcher finally reveals Home.
        var goHome = tracker.OnForegroundPackage("com.google.android.apps.nexuslauncher", Launchers);
        Assert.Equal(OnVisibleMode.Reveal, goHome.HomeAction);
    }

    [Fact]
    public void TransientSystemUiOverlays_DoNotCauseFalseHideOrReveal()
    {
        var tracker = new VisibilityTriggerTracker();
        tracker.Initialize(screenOn: true, keyguardLocked: false, isLauncherForeground: true);

        var shade = tracker.OnForegroundPackage("com.android.systemui", Launchers);
        Assert.Equal(OnVisibleMode.None, shade.HomeAction);
        Assert.True(tracker.IsHomeVisible);

        var perm = tracker.OnForegroundPackage("com.google.android.permissioncontroller", Launchers);
        Assert.Equal(OnVisibleMode.None, perm.HomeAction);
        Assert.True(tracker.IsHomeVisible);

        // Still on launcher after closing notification shade: no false Reveal.
        var back = tracker.OnForegroundPackage("com.google.android.apps.nexuslauncher", Launchers);
        Assert.Equal(OnVisibleMode.None, back.HomeAction);
    }

    [Fact]
    public void LaunchingAppFromHome_TriggersHideOnce_AndScreenOffWhileInAppDoesNotDoubleHide()
    {
        var tracker = new VisibilityTriggerTracker();
        tracker.Initialize(screenOn: true, keyguardLocked: false, isLauncherForeground: true);

        var launch = tracker.OnForegroundPackage("com.android.chrome", Launchers);
        Assert.Equal(OnVisibleMode.Hide, launch.HomeAction);
        Assert.False(tracker.IsHomeVisible);

        // Turning screen off while already inside an app must not re-fire Home Hide.
        var off = tracker.OnScreenOff();
        Assert.Equal(OnVisibleMode.None, off.HomeAction);
        Assert.Equal(OnVisibleMode.None, off.LockAction);
    }

    [Fact]
    public void ScreenOffFromHome_TriggersHomeHideOnce()
    {
        var tracker = new VisibilityTriggerTracker();
        tracker.Initialize(screenOn: true, keyguardLocked: false, isLauncherForeground: true);

        var off = tracker.OnScreenOff();
        Assert.Equal(OnVisibleMode.Hide, off.HomeAction);
        Assert.Equal(OnVisibleMode.None, off.LockAction);
    }

    [Fact]
    public void HomeKeyPress_OnlyTriggersRevealWhenLeavingApp_NeverTriggersHide()
    {
        var tracker = new VisibilityTriggerTracker();
        tracker.Initialize(screenOn: true, keyguardLocked: false, isLauncherForeground: false);

        var firstHome = tracker.OnHomeKeyPressed();
        Assert.Equal(OnVisibleMode.Reveal, firstHome.HomeAction);
        Assert.Equal(OnVisibleMode.None, firstHome.LockAction);

        // Pressing Home again while already on Home does nothing.
        var secondHome = tracker.OnHomeKeyPressed();
        Assert.Equal(OnVisibleMode.None, secondHome.HomeAction);
    }
}
