using System;
using System.Collections.Generic;
using System.Linq;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Imaging;

namespace ScreenPainter.Tests;

public class CloudCachePolicyTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SelectCandidate_PrefersFreshUnshownFilesOverConsumedOnes()
    {
        var files = new List<CachedFileEntry>
        {
            new("/cache/a.jpg", "key-a", BaseTime.AddMinutes(-30)),
            new("/cache/b.jpg", "key-b", BaseTime.AddMinutes(-20)),
            new("/cache/c.jpg", "key-c", BaseTime.AddMinutes(-10))
        };
        var history = new List<ShownImage>
        {
            new("key-a", BaseTime.AddMinutes(-5))
        };

        var result = CloudCachePolicy.SelectCandidate(
            files, history, avoidRecentRepeats: true, rotationWindow: 5, timeWindowMinutes: 60, poolSize: 10, BaseTime);

        Assert.NotNull(result);
        Assert.Equal("key-b", result!.Selected.Key);
        Assert.False(result.UsedFallback);
    }

    [Fact]
    public void SelectCandidate_ScansPastFirstFiveFilesWhenFreshExistsLater()
    {
        var files = Enumerable.Range(1, 10)
            .Select(i => new CachedFileEntry($"/cache/{i}.jpg", $"key-{i}", BaseTime.AddMinutes(-20 + i)))
            .ToList();

        // First 6 files already shown; files 7..10 are still fresh.
        var history = Enumerable.Range(1, 6)
            .Select(i => new ShownImage($"key-{i}", BaseTime.AddMinutes(-5 + i * 0.1)))
            .Reverse()
            .ToList();

        var result = CloudCachePolicy.SelectCandidate(
            files, history, avoidRecentRepeats: true, rotationWindow: 5, timeWindowMinutes: 60, poolSize: 10, BaseTime);

        Assert.NotNull(result);
        Assert.Equal("key-7", result!.Selected.Key);
        Assert.False(result.UsedFallback);
    }

    [Fact]
    public void SelectCandidate_OfflineWithFiveRetainedImages_CyclesAllFiveWithoutStickingToOne()
    {
        var files = Enumerable.Range(1, 5)
            .Select(i => new CachedFileEntry($"/cache/{i}.jpg", $"key-{i}", BaseTime.AddHours(-2).AddMinutes(i)))
            .ToList();

        // Simulate 10 offline rotations inside the 60-minute repeat window.
        var history = new List<ShownImage>();
        var pickedOrder = new List<string>();
        var now = BaseTime;

        for (int step = 0; step < 10; step++)
        {
            var result = CloudCachePolicy.SelectCandidate(
                files, history, avoidRecentRepeats: true, rotationWindow: 5, timeWindowMinutes: 60, poolSize: 10, now);

            Assert.NotNull(result);
            pickedOrder.Add(result!.Selected.Key);

            // Mirror RecentImageHistory.RecordAppliedAsync (newest-first, deduped).
            history.RemoveAll(h => h.Key == result.Selected.Key);
            history.Insert(0, new ShownImage(result.Selected.Key, now));
            now = now.AddMinutes(3);
        }

        // First 5 rotations show each distinct image once; next 5 repeat the exact round-robin order.
        Assert.Equal(new[] { "key-1", "key-2", "key-3", "key-4", "key-5" }, pickedOrder.Take(5));
        Assert.Equal(new[] { "key-1", "key-2", "key-3", "key-4", "key-5" }, pickedOrder.Skip(5));
    }

    [Fact]
    public void IsConsumed_TreatsRedownloadedImageWithNewerWriteTimeAsFresh()
    {
        var history = new List<ShownImage> { new("key-a", BaseTime.AddHours(-2)) };
        var lastShown = CloudCachePolicy.BuildLastShownMap(history);

        var redownloaded = new CachedFileEntry("/cache/a.jpg", "key-a", BaseTime.AddMinutes(-1));
        var shownAfterDownload = new CachedFileEntry("/cache/a.jpg", "key-a", BaseTime.AddHours(-3));

        Assert.False(CloudCachePolicy.IsConsumed(redownloaded, lastShown));
        Assert.True(CloudCachePolicy.IsConsumed(shownAfterDownload, lastShown));
    }

    [Fact]
    public void ShouldTriggerRefill_WaitsUntilLowWatermarkWhenCacheIsFull()
    {
        // Target=10, LowWatermark=3: stay quiet while 4..10 fresh images remain.
        Assert.False(CloudCachePolicy.ShouldTriggerRefill(totalCount: 10, freshCount: 9, targetCount: 10, lowWatermark: 3));
        Assert.False(CloudCachePolicy.ShouldTriggerRefill(totalCount: 10, freshCount: 4, targetCount: 10, lowWatermark: 3));

        // Trigger batch refill at or below watermark, or if total disk count is below target.
        Assert.True(CloudCachePolicy.ShouldTriggerRefill(totalCount: 10, freshCount: 3, targetCount: 10, lowWatermark: 3));
        Assert.True(CloudCachePolicy.ShouldTriggerRefill(totalCount: 10, freshCount: 0, targetCount: 10, lowWatermark: 3));
        Assert.True(CloudCachePolicy.ShouldTriggerRefill(totalCount: 6, freshCount: 6, targetCount: 10, lowWatermark: 3));
    }

    [Fact]
    public void SelectConsumedFilesToPrune_NeverDeletesAtOrBelowTargetAndPrunesOldestShownExcessOnly()
    {
        var files = new List<CachedFileEntry>
        {
            new("/cache/c1.jpg", "c1", BaseTime.AddHours(-3)),
            new("/cache/c2.jpg", "c2", BaseTime.AddHours(-3)),
            new("/cache/c3.jpg", "c3", BaseTime.AddHours(-3)),
            new("/cache/f1.jpg", "f1", BaseTime.AddMinutes(-2)),
            new("/cache/f2.jpg", "f2", BaseTime.AddMinutes(-1))
        };
        var history = new List<ShownImage>
        {
            new("c3", BaseTime.AddMinutes(-10)),
            new("c2", BaseTime.AddMinutes(-20)),
            new("c1", BaseTime.AddMinutes(-30))
        };

        // At targetCount=5 -> 0 deletions (offline reserve preserved intact).
        Assert.Empty(CloudCachePolicy.SelectConsumedFilesToPrune(files, history, targetCount: 5, minRetainedCount: 5));

        // After 2 new fresh files arrive (7 total, target=5) -> prunes 2 oldest-shown consumed files (c1, c2).
        files.Add(new CachedFileEntry("/cache/f3.jpg", "f3", BaseTime));
        files.Add(new CachedFileEntry("/cache/f4.jpg", "f4", BaseTime.AddSeconds(1)));

        var pruned = CloudCachePolicy.SelectConsumedFilesToPrune(files, history, targetCount: 5, minRetainedCount: 5);
        Assert.Equal(new[] { "c1", "c2" }, pruned.Select(p => p.Key));
    }

    [Fact]
    public void SelectFilesToEvictForSizeLimit_ProtectsCollectionOfflineReserveFloorFirst()
    {
        const long Mb = 1024 * 1024;
        var files = new List<CachedFileEntry>();

        // Collection A: 5 files (at floor=5), older timestamps.
        for (int i = 0; i < 5; i++)
            files.Add(new CachedFileEntry($"/cache/A/{i}.jpg", $"a-{i}", BaseTime.AddHours(-10).AddMinutes(i), 20 * Mb, "col-A"));

        // Collection B: 8 files (3 above floor=5), newer timestamps.
        for (int i = 0; i < 8; i++)
            files.Add(new CachedFileEntry($"/cache/B/{i}.jpg", $"b-{i}", BaseTime.AddHours(-2).AddMinutes(i), 20 * Mb, "col-B"));

        // Total = 13 * 20MB = 260MB, limit = 200MB -> needs 60MB freed (3 files).
        // Must evict 3 oldest from col-B (above floor) rather than draining col-A below floor!
        var evicted = CloudCachePolicy.SelectFilesToEvictForSizeLimit(files, maxSizeBytes: 200 * Mb, minRetainedPerCollection: 5);

        Assert.Equal(3, evicted.Count);
        Assert.All(evicted, e => Assert.Equal("col-B", e.CollectionId));
        Assert.Equal(new[] { "b-0", "b-1", "b-2" }, evicted.Select(e => e.Key));
    }

    [Fact]
    public void FilterUncachedCandidates_ExcludesAlreadyCachedKeys()
    {
        var remote = new[] { "https://nas/a.jpg", "https://nas/b.jpg", "https://nas/c.jpg" };
        var cachedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ImageKey.Compute("https://nas/b.jpg")
        };

        var uncached = CloudCachePolicy.FilterUncachedCandidates(remote, cachedKeys, ImageKey.Compute);

        Assert.Equal(new[] { "https://nas/a.jpg", "https://nas/c.jpg" }, uncached);
    }
}
