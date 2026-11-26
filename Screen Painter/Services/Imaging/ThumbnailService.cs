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
    private readonly IEnumerable<IStorageProvider> _storageProviders;
    private readonly ILogger<ThumbnailService> _logger;
    private readonly SemaphoreSlim _jobLimiter;
    private readonly Dictionary<string, DateTime> _lastSizeChecks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SizeCheckInterval = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How stale a cache file's timestamp may get before a hit rewrites it. Eviction orders by that
    /// timestamp, so it is the cache's recency clock; rewriting it on every tile would turn a scroll
    /// into hundreds of metadata writes, and one write a minute is enough to keep the order honest.
    /// </summary>
    private static readonly TimeSpan CacheTouchInterval = TimeSpan.FromMinutes(1);
    private readonly object _sizeCheckLock = new();

    private const string ThumbsDirName = "thumbs";
    private const string PreviewsDirName = "previews";

    public ThumbnailService(IEnumerable<IStorageProvider> storageProviders, ILogger<ThumbnailService> logger)
    {
        _storageProviders = storageProviders;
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
    /// The file name for one picture's cached copy. The folder is part of the key because the same
    /// identifier can exist in two accounts (or two local folders), and the source's last-write time
    /// is part of it so an edited picture never keeps showing its old thumbnail.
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
            // Unreadable local file — fall back to the identifier alone rather than failing the cache.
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

    public (int Width, int Height)? GetImageDimensions(string path)
    {
#if ANDROID
        try
        {
            if (string.IsNullOrEmpty(path))
                return null;

            var boundsOptions = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };

            // A local picture arrives either as a real filesystem path or as a content:// URI from
            // the system picker, and only the path form can be handed to DecodeFile. Reading the
            // header off a stream covers both, and stays bounds-only so no pixels are decoded.
            using (var stream = OpenReadStream(path))
            {
                if (stream == null)
                    return null;

                Android.Graphics.BitmapFactory.DecodeStream(stream, null, boundsOptions);
            }

            if (boundsOptions.OutWidth <= 0 || boundsOptions.OutHeight <= 0)
                return null;

            // The header reports the stored (usually landscape) size. At 90/270 degrees the picture
            // displays rotated, so its usable size has the sides swapped; without this the
            // auto-framing gate compares a portrait picture against a landscape shape.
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
    /// <summary>
    /// Opens a picture for header-only reading, whichever form its identifier takes. Returns
    /// <c>null</c> rather than throwing, so callers treat an unreadable picture as "unknown size".
    /// </summary>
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
        // Local originals are already on disk — use them directly at full resolution, zero copies.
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

            var provider = _storageProviders.FirstOrDefault(p => p.SupportedType == folder.Type);
            if (provider == null)
                return null;

            // One unique name per job: two tiles for the same picture used to share a single ".tmp"
            // file, so one job could delete the file the other was still writing.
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
                    // Ignore temp cleanup failures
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

        // Cameras store portrait photos as landscape pixels plus an EXIF orientation tag, so the
        // thumbnail has to be rotated before it is written or every portrait picture shows sideways.
        var bitmap = ImageOrientation.Apply(decoded, ImageOrientation.ReadFile(sourcePath));

        // Compressed to a private temporary name and moved into place only once it is complete: a
        // failed compression used to leave a truncated JPEG at the final name, which File.Exists then
        // served as a valid thumbnail forever.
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
                // Ignore temp cleanup failures
            }

            bitmap.Recycle();
            bitmap.Dispose();
        }
#else
        File.Copy(sourcePath, destPath, overwrite: true);
        return true;
#endif
    }

    private void ScheduleCacheLimitEnforcement(string dirName, long limitBytes)
    {
        lock (_sizeCheckLock)
        {
            var now = DateTime.UtcNow;
            if (_lastSizeChecks.TryGetValue(dirName, out var last) && now - last < SizeCheckInterval)
                return;
            _lastSizeChecks[dirName] = now;
        }

        // Run eviction on a background thread so the file enumeration/deletion never
        // blocks the thumbnail job pipeline (the _jobLimiter semaphore holder).
        _ = Task.Run(() => EnforceCacheLimit(dirName, limitBytes));
    }

    /// <summary>
    /// Marks a cache file as just used. Eviction reads this timestamp to decide what is cold, and
    /// without a touch on a hit it would only know how long ago each file was <i>created</i> — so a
    /// thumbnail shown on every scroll was evicted long before ones nobody had opened.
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
            // A cache hit must not fail because its recency stamp could not be refreshed.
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

            // Oldest first by recency, not by creation: a thumbnail that is still being served (its
            // timestamp is refreshed on every hit) must outlive one that was generated once and
            // never looked at again. Creation order kept the newest files forever, however cold.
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
                    // File in use by a concurrent job — skip it this round.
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
