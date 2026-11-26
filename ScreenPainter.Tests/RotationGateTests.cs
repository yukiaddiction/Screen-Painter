using System;
using Screen_Painter.Models;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

public class RotationGateTests
{
    private const double Cooldown = 2.0;

    [Fact]
    public void FirstClaim_OnEmptyGate_Succeeds()
    {
        var gate = new RotationGate();
        var now = DateTime.Now;

        Assert.True(gate.TryBeginRotation("a", Cooldown, now));
    }

    [Fact]
    public void SimultaneousClaims_SameInstant_OnlyOneWins()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);

        bool first = gate.TryBeginRotation("collection-1", Cooldown, now);
        bool second = gate.TryBeginRotation("collection-1", Cooldown, now);

        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public void ConcurrentClaims_ManyThreads_ExactlyOneWinsPerWindow()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        int winners = 0;

        System.Threading.Tasks.Parallel.For(0, 64, _ =>
        {
            if (gate.TryBeginRotation("shared", Cooldown, now))
                System.Threading.Interlocked.Increment(ref winners);
        });

        Assert.Equal(1, winners);
    }

    [Fact]
    public void SecondClaim_WithinCooldown_Fails()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);

        Assert.True(gate.TryBeginRotation("a", Cooldown, now));
        Assert.False(gate.TryBeginRotation("a", Cooldown, now.AddSeconds(1)));
    }

    [Fact]
    public void Claim_AfterCooldownElapsed_Succeeds()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);

        Assert.True(gate.TryBeginRotation("a", Cooldown, now));
        Assert.True(gate.TryBeginRotation("a", Cooldown, now.AddSeconds(3)));
    }

    [Fact]
    public void DifferentCollections_DoNotBlockEachOther()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);

        Assert.True(gate.TryBeginRotation("a", Cooldown, now));
        Assert.True(gate.TryBeginRotation("b", Cooldown, now));
    }

    [Fact]
    public void ShouldRotateTimerCollection_NoHistory_ReturnsTrue()
    {
        var gate = new RotationGate();
        var collection = new WallpaperCollection { TimerIntervalMinutes = 15 };

        Assert.True(gate.ShouldRotateTimerCollection(collection, DateTime.Now));
    }

    [Fact]
    public void ShouldRotateTimerCollection_BeforeInterval_ReturnsFalse()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        var collection = new WallpaperCollection { Id = "c", TimerIntervalMinutes = 15 };
        gate.CommitRotation("c", now);

        Assert.False(gate.ShouldRotateTimerCollection(collection, now.AddMinutes(10)));
    }

    [Fact]
    public void ShouldRotateTimerCollection_AtOrAfterInterval_ReturnsTrue()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        var collection = new WallpaperCollection { Id = "c", TimerIntervalMinutes = 15 };
        gate.CommitRotation("c", now);

        Assert.True(gate.ShouldRotateTimerCollection(collection, now.AddMinutes(15)));
    }

    [Fact]
    public void CommitRotation_ThenTryBegin_RespectsCooldown()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);

        gate.CommitRotation("c", now);

        Assert.False(gate.TryBeginRotation("c", Cooldown, now.AddSeconds(1)));
        Assert.True(gate.TryGetLastRotated("c", out var stamp));
        Assert.Equal(now, stamp);
    }

    [Fact]
    public void PruneToValidIds_RemovesDeletedCollections()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        gate.CommitRotation("existing", now);
        gate.CommitRotation("deleted", now);

        gate.PruneToValidIds(new[] { "existing" });

        Assert.True(gate.TryGetLastRotated("existing", out _));
        Assert.False(gate.TryGetLastRotated("deleted", out _));
    }

    [Fact]
    public void PruneToValidIds_CaseInsensitive_KeepsValid()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        gate.CommitRotation("ABC", now);

        gate.PruneToValidIds(new[] { "abc" });

        Assert.True(gate.TryGetLastRotated("ABC", out _));
    }

    [Fact]
    public void PruneToValidIds_AllValid_KeepsEverything()
    {
        var gate = new RotationGate();
        var now = new DateTime(2026, 1, 1, 12, 0, 0);
        gate.CommitRotation("a", now);
        gate.CommitRotation("b", now);

        gate.PruneToValidIds(new[] { "a", "b" });

        Assert.Equal(2, gate.Count);
    }
}
