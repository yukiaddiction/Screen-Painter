using System;
using System.Collections.Generic;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

/// <summary>
/// Rotation gate persistence and rollback. Guards against an in-memory-only gate (a restarted service
/// rotated immediately) and claims outliving an apply that never produced a wallpaper.
/// </summary>
public class RotationGatePersistenceTests
{
    private sealed class FakeStore : IRotationStore
    {
        public Dictionary<string, DateTime> Values { get; } = new(StringComparer.Ordinal);

        public DateTime? Get(string key) => Values.TryGetValue(key, out var value) ? value : null;

        public void Set(string key, DateTime utc) => Values[key] = utc;

        public void Remove(string key) => Values.Remove(key);
    }

    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AClaim_DoesNotPersistByItself()
    {
        var store = new FakeStore();
        var gate = new RotationGate(store);

        Assert.True(gate.TryBeginRotation("c1", 600, Now));

        // Only a committed apply may look "recently rotated" after a restart.
        Assert.Empty(store.Values);
    }

    [Fact]
    public void ACommittedRotation_SurvivesARestart()
    {
        var store = new FakeStore();
        var first = new RotationGate(store);
        Assert.True(first.TryBeginRotation("c1", 600, Now));
        first.CommitRotation("c1", Now);

        var restarted = new RotationGate(store);

        Assert.False(restarted.TryBeginRotation("c1", 600, Now.AddMinutes(1)));
        Assert.True(restarted.TryBeginRotation("c1", 600, Now.AddMinutes(11)));
    }

    [Fact]
    public void AReleasedClaim_DoesNotBlockTheNextAttempt()
    {
        var store = new FakeStore();
        var gate = new RotationGate(store);

        Assert.True(gate.TryBeginRotation("c1", 600, Now));
        gate.ReleaseClaim("c1");

        // Otherwise a failed apply would freeze the collection for a whole cooldown.
        Assert.True(gate.TryBeginRotation("c1", 600, Now.AddSeconds(5)));
        Assert.Empty(store.Values);
    }

    [Fact]
    public void PruningADeletedCollection_AlsoForgetsItOnDisk()
    {
        var store = new FakeStore();
        var gate = new RotationGate(store);
        Assert.True(gate.TryBeginRotation("gone", 0, Now));
        gate.CommitRotation("gone", Now);

        gate.PruneToValidIds(new[] { "kept" });

        Assert.Empty(store.Values);
        Assert.Equal(0, gate.Count);
    }

    [Fact]
    public void ReleaseClaim_AfterPreviousCommit_PreservesCommittedTimestamp()
    {
        var store = new FakeStore();
        var gate = new RotationGate(store);
        var committedAt = Now;
        var failedAttemptAt = Now.AddMinutes(20);

        Assert.True(gate.TryBeginRotation("c1", 2, committedAt));
        gate.CommitRotation("c1", committedAt);

        Assert.True(gate.TryBeginRotation("c1", 2, failedAttemptAt));
        gate.ReleaseClaim("c1");

        // Prior committed timestamp remains intact on disk and in memory, while the failed claim is cleared.
        Assert.Equal(committedAt, store.Get("c1"));
        Assert.Equal(committedAt, gate.GetLastCommittedUtc("c1"));
        Assert.True(gate.TryBeginRotation("c1", 2, failedAttemptAt.AddSeconds(1)));
    }

    [Fact]
    public void SurfaceKeys_AreIndependentAndPrunedWithParentCollection()
    {
        var store = new FakeStore();
        var gate = new RotationGate(store);
        var homeKey = RotationGateKeys.ForSurface("c1", Screen_Painter.Models.TargetScreen.Home);
        var lockKey = RotationGateKeys.ForSurface("c1", Screen_Painter.Models.TargetScreen.Lock);

        Assert.True(gate.TryBeginRotation(lockKey, 60, Now));
        gate.CommitRotation(lockKey, Now);

        // Rotating Lock must not block Home cooldown on the same collection.
        Assert.True(gate.TryBeginRotation(homeKey, 60, Now.AddSeconds(1)));
        gate.CommitRotation(homeKey, Now.AddSeconds(1));

        gate.PruneToValidIds(new[] { "c1" });
        Assert.Equal(2, gate.Count);

        gate.PruneToValidIds(Array.Empty<string>());
        Assert.Equal(0, gate.Count);
        Assert.Empty(store.Values);
    }

    [Fact]
    public void SurfaceKey_FallsBackToLegacyPersistedCollectionTimestamp()
    {
        var store = new FakeStore();
        store.Set("c1", Now);
        var gate = new RotationGate(store);
        var collection = new Screen_Painter.Models.WallpaperCollection { Id = "c1", TimerIntervalMinutes = 15 };

        Assert.False(gate.ShouldRotateTimerSurface(collection, Screen_Painter.Models.TargetScreen.Home, Now.AddMinutes(5)));
        Assert.True(gate.ShouldRotateTimerSurface(collection, Screen_Painter.Models.TargetScreen.Home, Now.AddMinutes(15)));
    }
}
