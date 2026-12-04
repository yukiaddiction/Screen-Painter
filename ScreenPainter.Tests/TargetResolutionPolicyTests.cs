using Screen_Painter.Models;
using Screen_Painter.Services.Scheduling;

namespace ScreenPainter.Tests;

public class TargetResolutionPolicyTests
{
    [Fact]
    public void SeparateHomeAndLockCollections_BothResolveIndependently()
    {
        var home = new WallpaperCollection { Id = "h", Name = "Home", Target = TargetScreen.Home };
        var lockOnly = new WallpaperCollection { Id = "l", Name = "Lock", Target = TargetScreen.Lock };

        var resolved = TargetResolutionPolicy.Resolve(new[] { home, lockOnly });

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, a => a.Collection == home && a.EffectiveTarget == TargetScreen.Home);
        Assert.Contains(resolved, a => a.Collection == lockOnly && a.EffectiveTarget == TargetScreen.Lock);
    }

    [Fact]
    public void DedicatedLockCollection_BeatsBothCollectionOnLockSurface()
    {
        var both = new WallpaperCollection { Id = "b", Name = "Both", Target = TargetScreen.Both };
        var lockOnly = new WallpaperCollection { Id = "l", Name = "Lock", Target = TargetScreen.Lock };

        var resolved = TargetResolutionPolicy.Resolve(new[] { both, lockOnly });

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, a => a.Collection == both && a.EffectiveTarget == TargetScreen.Home);
        Assert.Contains(resolved, a => a.Collection == lockOnly && a.EffectiveTarget == TargetScreen.Lock);
    }

    [Fact]
    public void DedicatedHomeCollection_BeatsBothCollectionOnHomeSurface()
    {
        var both = new WallpaperCollection { Id = "b", Name = "Both", Target = TargetScreen.Both };
        var homeOnly = new WallpaperCollection { Id = "h", Name = "Home", Target = TargetScreen.Home };

        var resolved = TargetResolutionPolicy.Resolve(new[] { both, homeOnly });

        Assert.Equal(2, resolved.Count);
        Assert.Contains(resolved, a => a.Collection == homeOnly && a.EffectiveTarget == TargetScreen.Home);
        Assert.Contains(resolved, a => a.Collection == both && a.EffectiveTarget == TargetScreen.Lock);
    }

    [Fact]
    public void SingleBothCollection_ResolvesToSingleCombinedApply()
    {
        var both = new WallpaperCollection { Id = "b", Name = "Both", Target = TargetScreen.Both };

        var resolved = TargetResolutionPolicy.Resolve(new[] { both });

        var single = Assert.Single(resolved);
        Assert.Same(both, single.Collection);
        Assert.Equal(TargetScreen.Both, single.EffectiveTarget);
    }

    [Fact]
    public void SurfaceScope_HomeOnly_NeverTouchesLock()
    {
        var both = new WallpaperCollection { Id = "b", Name = "Both", Target = TargetScreen.Both };
        var lockOnly = new WallpaperCollection { Id = "l", Name = "Lock", Target = TargetScreen.Lock };

        var resolved = TargetResolutionPolicy.Resolve(new[] { lockOnly, both }, TargetScreen.Home);

        var single = Assert.Single(resolved);
        Assert.Same(both, single.Collection);
        Assert.Equal(TargetScreen.Home, single.EffectiveTarget);
    }

    [Fact]
    public void SurfaceScope_LockOnly_NeverTouchesHome()
    {
        var both = new WallpaperCollection { Id = "b", Name = "Both", Target = TargetScreen.Both };
        var homeOnly = new WallpaperCollection { Id = "h", Name = "Home", Target = TargetScreen.Home };

        var resolved = TargetResolutionPolicy.Resolve(new[] { homeOnly, both }, TargetScreen.Lock);

        var single = Assert.Single(resolved);
        Assert.Same(both, single.Collection);
        Assert.Equal(TargetScreen.Lock, single.EffectiveTarget);
    }

    [Fact]
    public void DuplicateSameTargetCollections_FirstWinsWithoutOverwritingTwice()
    {
        var first = new WallpaperCollection { Id = "h1", Target = TargetScreen.Home };
        var second = new WallpaperCollection { Id = "h2", Target = TargetScreen.Home };

        var resolved = TargetResolutionPolicy.Resolve(new[] { first, second });

        var single = Assert.Single(resolved);
        Assert.Same(first, single.Collection);
        Assert.Equal(TargetScreen.Home, single.EffectiveTarget);
    }
}
