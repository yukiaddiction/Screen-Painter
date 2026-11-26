using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using Screen_Painter.Models;
using Screen_Painter.Services.Storage;
#if ANDROID
using Screen_Painter.Platforms.Android;
#endif

namespace Screen_Painter.Services.Imaging;

public interface IThumbnailService
{
    string? GetExistingThumbnailPath(FolderSource folder, string identifier);
    void InvalidateThumbnail(FolderSource folder, string identifier);
    (int Width, int Height)? GetImageDimensions(string path);
    Task<string?> GetOrCreateThumbnailAsync(FolderSource folder, string identifier, CancellationToken ct = default);
    Task<string?> GetOrCreatePreviewAsync(FolderSource folder, string identifier, CancellationToken ct = default);
}

public class ThumbnailService : IThumbnailService
{
    private readonly IStorageProviderResolver _providerResolver;
    private readonly ILogger<ThumbnailService> _logger;
    private readonly SemaphoreSlim _jobLimiter;
    private readonly Dictionary<string, DateTime> _lastSizeChecks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SizeCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CacheTouchInterval = TimeSpan.FromMinutes(1);
    private readonly object _sizeCheckLock = new();

    private const string ThumbsDirName = "thumbs";
    private const string PreviewsDirName = "previews";

    public ThumbnailService(IStorageProviderResolver providerResolver, ILogger<ThumbnailService> logger)
    {
        _providerResolver = providerResolver;
        _logger = logger;
        var maxJobs = Math.Max(1, AppConstants.GalleryMaxParallelThumbnailJobs);
        _jobLimiter = new SemaphoreSlim(maxJobs, maxJobs);
    }

    private static string GetCacheDir(string dirName)
    {
        var dir = Path.Combine(FileSystem.CacheDirectory, dirName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string GetCachePath(string dirName, FolderSource folder, string identifier)
    {
        return Path.Combine(GetCacheDir(dirName), $"{GetCacheKey(folder, identifier)}.jpg");
    }

    /// <summary>
    /// Hashes folder + identifier + source last-write time: the same identifier can exist in two
    /// accounts, and an edited local picture must not keep its old thumbnail.
    /// </summary>
    private static string GetCacheKey(FolderSource folder, string identifier)
    {
        long lastModifiedTicks = 0;
        try
        {
            if (!identifier.StartsWith("content://", StringComparison.OrdinalIgnoreCase) && File.Exists(identifier))
                lastModifiedTicks = File.GetLastWriteTimeUtc(identifier).Ticks;
        }
        catch
        {
            // Unreadable file: key on the identifier alone rather than failing the cache.
        }

        return ImageKey.Compute($"{folder.Id}|{identifier}|{lastModifiedTicks}");
    }

    public string? GetExistingThumbnailPath(FolderSource folder, string identifier)
    {
        if (folder == null || string.IsNullOrEmpty(identifier))
            return null;

        var path = GetCachePath(ThumbsDirName, folder, identifier);
        if (!File.Exists(path))
            return null;

        TouchCacheFile(path);
        return path;
    }

    public void InvalidateThumbnail(FolderSource folder, string identifier)
    {
        if (folder == null || string.IsNullOrEmpty(identifier))
            return;

        try
        {
            var thumbPath = GetCachePath(ThumbsDirName, folder, identifier);
            if (File.Exists(thumbPath))
                File.Delete(thumbPath);

            var previewPath = GetCachePath(PreviewsDirName, folder, identifier);
            if (File.Exists(previewPath))
                File.Delete(previewPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to invalidate thumbnail for {Id}", identifier);
        }
    }

    /// <summary>
    /// Display size read from the header only, with EXIF 90/270 rotation applied; otherwise the
    /// auto-framing gate would see a portrait photo stored as landscape pixels as landscape.
    /// </summary>
    public (int Width, int Height)? GetImageDimensions(string path)
    {
#if ANDROID
        try
        {
            if (string.IsNullOrEmpty(path))
                return null;

            var boundsOptions = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };

            // DecodeStream rather than DecodeFile so content:// URIs work too.
            using (var stream = OpenReadStream(path))
            {
                if (stream == null)
                    return null;

                Android.Graphics.BitmapFactory.DecodeStream(stream, null, boundsOptions);
            }

            if (boundsOptions.OutWidth <= 0 || boundsOptions.OutHeight <= 0)
                return null;

            int orientation;
            using (var stream = OpenReadStream(path))
            {
                orientation = ImageOrientation.Read(stream);
            }

            return ImageOrientation.RotateSize(boundsOptions.OutWidth, boundsOptions.OutHeight, orientation);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read image dimensions for {Path}", path);
        }

        return null;
#else
        return null;
#endif
    }

#if ANDROID
    /// <summary>Opens a path or content URI; returns <c>null</c> instead of throwing so callers treat it as "unknown size".</summary>
    private static Stream? OpenReadStream(string path)
    {
        try
        {
            if (path.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
            {
                var context = Android.App.Application.Context;
                var uri = Android.Net.Uri.Parse(path);
                if (uri != null && context?.ContentResolver != null)
                    return context.ContentResolver.OpenInputStream(uri);
            }

            if (File.Exists(path))
                return File.OpenRead(path);
        }
        catch
        {
        }

        return null;
    }
#endif

    public Task<string?> GetOrCreateThumbnailAsync(FolderSource folder, string identifier, CancellationToken ct = default)
    {
        return GetOrCreateScaledAsync(
            folder,
            identifier,
            ThumbsDirName,
            Math.Max(64, AppConstants.GalleryThumbnailMaxPixels),
            AppConstants.GalleryMaxThumbCacheSizeBytes,
            ct);
    }

    public Task<string?> GetOrCreatePreviewAsync(FolderSource folder, string identifier, CancellationToken ct = default)
    {
        // Local originals are already on disk, so they are served as is without a cached copy.
        if (folder.Type == StorageType.Local && File.Exists(identifier))
        {
            return Task.FromResult<string?>(identifier);
        }

        return GetOrCreateScaledAsync(
            folder,
            identifier,
            PreviewsDirName,
            Math.Max(256, AppConstants.GalleryPreviewMaxPixels),
            AppConstants.GalleryMaxPreviewCacheSizeBytes,
            ct);
    }

    /// <summary>
    /// Cache hit, or download + downscale under the parallel-job limiter. The existence check is
    /// repeated after acquiring the limiter because another job may have produced the file meanwhile.
    /// </summary>
    private async Task<string?> GetOrCreateScaledAsync(
        FolderSource folder,
        string identifier,
        string dirName,
        int maxPixels,
        long cacheLimitBytes,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(identifier))
            return null;

        var destPath = GetCachePath(dirName, folder, identifier);
        if (File.Exists(destPath))
        {
            TouchCacheFile(destPath);
            return destPath;
        }

        await _jobLimiter.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();

            if (File.Exists(destPath))
            {
                TouchCacheFile(destPath);
                return destPath;
            }

            var provider = _providerResolver.Resolve(folder.Type);
            if (provider == null)
                return null;

            // Unique per job so two tiles for the same picture never delete each other's temp file.
            var tmpPath = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var sourceStream = await provider.DownloadImageStreamAsync(folder, identifier, ct).ConfigureAwait(false))
                {
                    if (sourceStream == null)
                        return null;

                    ct.ThrowIfCancellationRequested();

                    using var tmpStream = File.Create(tmpPath);
                    await sourceStream.CopyToAsync(tmpStream, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();

                if (!GenerateScaledImage(tmpPath, destPath, maxPixels))
                    return null;

                ScheduleCacheLimitEnforcement(dirName, cacheLimitBytes);
                return destPath;
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                        File.Delete(tmpPath);
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scaled image generation failed for {Id}", identifier);
            return null;
        }
        finally
        {
            _jobLimiter.Release();
        }
    }

    private bool GenerateScaledImage(string sourcePath, string destPath, int maxPixels)
    {
#if ANDROID
        var boundsOptions = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
        Android.Graphics.BitmapFactory.DecodeFile(sourcePath, boundsOptions);

        if (boundsOptions.OutWidth <= 0 || boundsOptions.OutHeight <= 0)
            return false;

        // Largest power-of-two subsample that still leaves both sides at least maxPixels.
        int sampleSize = 1;
        int halfWidth = boundsOptions.OutWidth / 2;
        int halfHeight = boundsOptions.OutHeight / 2;
        while (halfWidth / sampleSize >= maxPixels && halfHeight / sampleSize >= maxPixels)
        {
            sampleSize *= 2;
        }

        var decodeOptions = new Android.Graphics.BitmapFactory.Options { InSampleSize = sampleSize };
        var decoded = Android.Graphics.BitmapFactory.DecodeFile(sourcePath, decodeOptions);
        if (decoded == null)
            return false;

        // Bake in the EXIF rotation, or portrait camera photos come out sideways.
        var bitmap = ImageOrientation.Apply(decoded, ImageOrientation.ReadFile(sourcePath));

        // Write to a temp name and move into place, so a failed compress never leaves a truncated
        // JPEG that File.Exists would treat as a valid cache hit forever.
        var outputPath = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var output = File.Create(outputPath))
            {
                if (!bitmap.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg!, 80, output))
                    return false;
            }

            File.Move(outputPath, destPath, overwrite: true);
            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch
            {
            }

            bitmap.Recycle();
            bitmap.Dispose();
        }
#else
        File.Copy(sourcePath, destPath, overwrite: true);
        return true;
#endif
    }

    /// <summary>
    /// Throttled to once per minute per directory, and run off-thread so eviction never blocks a job
    /// holding the limiter.
    /// </summary>
    private void ScheduleCacheLimitEnforcement(string dirName, long limitBytes)
    {
        lock (_sizeCheckLock)
        {
            var now = DateTime.UtcNow;
            if (_lastSizeChecks.TryGetValue(dirName, out var last) && now - last < SizeCheckInterval)
                return;
            _lastSizeChecks[dirName] = now;
        }

        _ = Task.Run(() => EnforceCacheLimit(dirName, limitBytes));
    }

    /// <summary>
    /// Refreshes the last-write time that eviction uses as its recency clock (LRU, not creation order).
    /// Rate-limited to once a minute per file so scrolling doesn't turn into hundreds of metadata writes.
    /// </summary>
    private static void TouchCacheFile(string path)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < CacheTouchInterval)
                return;

            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch
        {
            // A cache hit must not fail just because its recency stamp could not be refreshed.
        }
    }

    private void EnforceCacheLimit(string dirName, long limitBytes)
    {
        try
        {
            var cacheDir = GetCacheDir(dirName);
            long totalSize = 0;
            var allFiles = new List<FileInfo>();

            foreach (var file in Directory.GetFiles(cacheDir))
            {
                var fi = new FileInfo(file);
                totalSize += fi.Length;
                allFiles.Add(fi);
            }

            if (totalSize <= limitBytes)
                return;

            // Least recently used first; TouchCacheFile keeps served files' timestamps fresh.
            allFiles.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            int evicted = 0;
            foreach (var file in allFiles)
            {
                try
                {
                    file.Delete();
                    totalSize -= file.Length;
                    evicted++;
                }
                catch (IOException)
                {
                    // In use by a concurrent job; skip it this round.
                }
                if (totalSize <= limitBytes)
                    break;
            }

            _logger.LogInformation("{Dir} cache eviction: removed {Count} files to stay under limit", dirName, evicted);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Dir} cache enforcement failed: {Message}", dirName, ex.Message);
        }
    }
}
