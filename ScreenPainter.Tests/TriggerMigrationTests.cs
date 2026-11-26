using Screen_Painter.Models;

namespace ScreenPainter.Tests;

public class TriggerMigrationTests
{
    [Fact]
    public void Migrate_LegacyTimer_EnablesTimerOnly()
    {
        var collection = new WallpaperCollection { Trigger = TriggerType.Timer };

        collection.MigrateTriggerIfNeeded();

        Assert.True(collection.IsTimerEnabled);
        Assert.False(collection.IsScreenAwakeEnabled);
        Assert.Equal(OnVisibleMode.None, collection.OnVisibleMode);
        Assert.True(collection.TriggersMigrated);
    }

    [Fact]
    public void Migrate_LegacyScreenAwake_EnablesScreenAwakeOnly()
    {
        var collection = new WallpaperCollection { Trigger = TriggerType.ScreenAwake };

        collection.MigrateTriggerIfNeeded();

        Assert.False(collection.IsTimerEnabled);
        Assert.True(collection.IsScreenAwakeEnabled);
        Assert.Equal(OnVisibleMode.None, collection.OnVisibleMode);
        Assert.True(collection.TriggersMigrated);
    }

    [Fact]
    public void Migrate_LegacyOnVisible_EnablesReveal()
    {
        var collection = new WallpaperCollection { Trigger = TriggerType.OnVisible };

        collection.MigrateTriggerIfNeeded();

        Assert.False(collection.IsTimerEnabled);
        Assert.False(collection.IsScreenAwakeEnabled);
        Assert.Equal(OnVisibleMode.Reveal, collection.OnVisibleMode);
        Assert.True(collection.TriggersMigrated);
    }

    [Fact]
    public void Migrate_WhenFlagsAlreadySet_LeavesThemUntouched()
    {
        var collection = new WallpaperCollection
        {
            Trigger = TriggerType.Timer,
            IsTimerEnabled = true,
            IsScreenAwakeEnabled = true,
            OnVisibleMode = OnVisibleMode.Reveal
        };

        collection.MigrateTriggerIfNeeded();

        Assert.True(collection.IsTimerEnabled);
        Assert.True(collection.IsScreenAwakeEnabled);
        Assert.Equal(OnVisibleMode.Reveal, collection.OnVisibleMode);
    }

    [Fact]
    public void Migrate_IsIdempotent()
    {
        var collection = new WallpaperCollection { Trigger = TriggerType.ScreenAwake };

        collection.MigrateTriggerIfNeeded();
        // A user's later change must survive a re-run instead of being re-derived from the legacy trigger.
        collection.IsScreenAwakeEnabled = false;
        collection.MigrateTriggerIfNeeded();

        Assert.False(collection.IsScreenAwakeEnabled);
        Assert.False(collection.IsTimerEnabled);
    }

    [Fact]
    public void Migrate_AlreadyMigratedWithNoFlags_DoesNotReenable()
    {
        var collection = new WallpaperCollection
        {
            Trigger = TriggerType.Timer,
            TriggersMigrated = true,
            IsTimerEnabled = false,
            IsScreenAwakeEnabled = false
        };

        collection.MigrateTriggerIfNeeded();

        Assert.False(collection.IsTimerEnabled);
        Assert.False(collection.IsScreenAwakeEnabled);
    }
}
