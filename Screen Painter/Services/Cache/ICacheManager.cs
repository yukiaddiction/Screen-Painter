using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// A cached file plus the stable identity of its image. The file is a throwaway copy (deleted after
/// each apply, re-downloaded later), so anything persistent such as face detections must key off
/// <see cref="DetectionKey"/>, which is the remote id for cloud images and the path for local ones.
/// </summary>
public class CachedImage
{
    public CachedImage(string filePath, string detectionKey)
    {
        FilePath = filePath;
        DetectionKey = detectionKey;
    }

    public string FilePath { get; }

    public string DetectionKey { get; }
}

public interface ICacheManager
{
    Task PreCacheCollectionAsync(WallpaperCollection collection, int targetCacheCount = 10);
    Task<string?> PopNextCachedImageAsync(WallpaperCollection collection);

    /// <summary>Also reports the stable detection key, so derived analysis survives delete-and-redownload cycles.</summary>
    Task<CachedImage?> PopNextCachedImageInfoAsync(WallpaperCollection collection);

    /// <summary>
    /// Candidates the predicate rejects are stepped past; this is how repeat prevention keeps a
    /// picture from returning too soon. An accept-all predicate behaves like the plain overload.
    /// </summary>
    Task<CachedImage?> PopNextCachedImageInfoAsync(
        WallpaperCollection collection,
        Func<string, bool> isAcceptable);

    Task RefillCacheQueueAsync(WallpaperCollection collection, int targetCacheCount = 10);
    Task<List<string>> GetCachedImagesAsync(string collectionId);
    Task DeleteCachedImageAsync(WallpaperCollection collection, string filePath);
}
