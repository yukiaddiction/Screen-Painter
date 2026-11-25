using System;
using System.Collections.Generic;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

/// <summary>
/// The gate's persistence and rollback. The defects: the gate lived only in memory, so a restarted
/// service rotated immediately; and a claim survived an apply that never produced a wallpaper.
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

        // Nothing has been applied yet, so nothing may look "recently rotated" after a restart.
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

        // One minute later, still inside the ten-minute cooldown.
        Assert.False(restarted.TryBeginRotation("c1", 600, Now.AddMinutes(1)));
        // After the cooldown it may rotate again.
        Assert.True(restarted.TryBeginRotation("c1", 600, Now.AddMinutes(11)));
    }

    [Fact]
    public void AReleasedClaim_DoesNotBlockTheNextAttempt()
    {
        var store = new FakeStore();
        var gate = new RotationGate(store);

        Assert.True(gate.TryBeginRotation("c1", 600, Now));
        gate.ReleaseClaim("c1");

        // A failed apply must not freeze the collection for a whole cooldown.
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
}
