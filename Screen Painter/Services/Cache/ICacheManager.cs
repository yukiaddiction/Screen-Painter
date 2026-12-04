using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// A cached file plus the stable identity of its image, so derived analysis (auto-framing, repeat
/// history) survives eviction-and-redownload cycles.
/// </summary>
public class CachedImage
{
    public CachedImage(string filePath, string detectionKey, bool usedFallback = false)
    {
        FilePath = filePath;
        DetectionKey = detectionKey;
        UsedFallback = usedFallback;
    }

    public string FilePath { get; }

    public string DetectionKey { get; }

    public bool UsedFallback { get; }
}

public interface ICacheManager
{
    Task PreCacheCollectionAsync(WallpaperCollection collection, int? targetCacheCount = null);
    Task<string?> PopNextCachedImageAsync(WallpaperCollection collection);

    /// <summary>Also reports the stable detection key, so derived analysis survives cache turnover.</summary>
    Task<CachedImage?> PopNextCachedImageInfoAsync(WallpaperCollection collection);

    /// <summary>
    /// Picks the best cached candidate using the collection's recent-apply history: prefers fresh
    /// unshown files and cycles retained consumed files least-recently-shown while offline.
    /// </summary>
    Task<CachedImage?> PopNextCachedImageInfoAsync(
        WallpaperCollection collection,
        IReadOnlyList<ShownImage> recentHistory,
        bool avoidRecentRepeats,
        int rotationWindow,
        int timeWindowMinutes,
        int poolSize);

    Task RefillCacheQueueAsync(WallpaperCollection collection, int? targetCacheCount = null);
    Task<List<string>> GetCachedImagesAsync(string collectionId);

    /// <summary>
    /// Called after a cached cloud image is applied and recorded in recent history. Keeps the file on
    /// disk as offline reserve and triggers a batched background refill only when fresh unshown images
    /// drop to or below the low watermark.
    /// </summary>
    Task OnCachedImageAppliedAsync(WallpaperCollection collection, string filePath);

    /// <summary>Clears any failure/exhaustion backoff for the collection (e.g. after user edits or manual retry).</summary>
    void ResetBackoff(string collectionId);
}
