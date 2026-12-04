using Screen_Painter.Models;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

public class ScreenAwakeCycleTrackerTests
{
    [Fact]
    public void SuccessfulScreenOffRotation_PreventsUnlockFailSafe_RegardlessOfSleepDuration()
    {
        var tracker = new ScreenAwakeCycleTracker();
        var homeKey = RotationGateKeys.ForSurface("c1", TargetScreen.Home);
        var lockKey = RotationGateKeys.ForSurface("c1", TargetScreen.Lock);

        tracker.BeginSleepCycle();
        tracker.RecordScreenOffRotation(homeKey);
        tracker.RecordScreenOffRotation(lockKey);

        Assert.False(tracker.NeedsUnlockFailSafe(homeKey));
        Assert.False(tracker.NeedsUnlockFailSafe(lockKey));
    }

    [Fact]
    public void MissedOrFailedScreenOff_TriggersUnlockFailSafeOnlyForMissingSurface()
    {
        var tracker = new ScreenAwakeCycleTracker();
        var homeKey = RotationGateKeys.ForSurface("c1", TargetScreen.Home);
        var lockKey = RotationGateKeys.ForSurface("c1", TargetScreen.Lock);

        tracker.BeginSleepCycle();
        tracker.RecordScreenOffRotation(lockKey);

        Assert.True(tracker.NeedsUnlockFailSafe(homeKey));
        Assert.False(tracker.NeedsUnlockFailSafe(lockKey));
    }

    [Fact]
    public void NextSleepCycle_ResetsPreviousCycleState()
    {
        var tracker = new ScreenAwakeCycleTracker();
        var key = RotationGateKeys.ForSurface("c1", TargetScreen.Home);

        tracker.BeginSleepCycle();
        tracker.RecordScreenOffRotation(key);
        Assert.False(tracker.NeedsUnlockFailSafe(key));

        tracker.CompleteUnlockCycle();
        Assert.True(tracker.NeedsUnlockFailSafe(key));

        tracker.BeginSleepCycle();
        Assert.True(tracker.NeedsUnlockFailSafe(key));
    }

    [Fact]
    public void Prune_RemovesDeletedCollectionSurfaceKeys()
    {
        var tracker = new ScreenAwakeCycleTracker();
        var kept = RotationGateKeys.ForSurface("kept", TargetScreen.Lock);
        var deleted = RotationGateKeys.ForSurface("gone", TargetScreen.Lock);

        tracker.BeginSleepCycle();
        tracker.RecordScreenOffRotation(kept);
        tracker.RecordScreenOffRotation(deleted);

        tracker.Prune(new[] { "kept" });

        Assert.False(tracker.NeedsUnlockFailSafe(kept));
        Assert.True(tracker.NeedsUnlockFailSafe(deleted));
    }
}
