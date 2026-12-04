using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using Screen_Painter.Models;
using Screen_Painter.Services.Imaging;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Storage;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// Per-collection download cache of cloud images, consumed oldest-first like a queue and refilled
/// in the background whenever it runs dry or a used image is deleted.
/// </summary>
public class CloudCacheManager : ICacheManager
{
    private readonly IStorageProviderResolver _providerResolver;
    private readonly ILogger<CloudCacheManager> _logger;
    private readonly IAutoFramingService? _autoFraming;
    private readonly IRecentImageHistory _recentHistory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _refillsInProgress = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> RefillLocks = new();

    private const long MinDetectableImageBytes = 4 * 1024;

    private const int MaxRemoteCandidateAttempts = 5;

    private const int MaxCandidateAttempts = 5;

    public CloudCacheManager(
        IStorageProviderResolver providerResolver,
        ILogger<CloudCacheManager> logger,
        IRecentImageHistory recentHistory,
        IAutoFramingService? autoFraming = null)
    {
        _providerResolver = providerResolver;
        _logger = logger;
        _recentHistory = recentHistory;
        _autoFraming = autoFraming;
    }

    private string GetCollectionCacheDir(string collectionId)
    {
        var dir = Path.Combine(FileSystem.CacheDirectory, "collection_cache", collectionId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    public Task<List<string>> GetCachedImagesAsync(string collectionId)
    {
        var cacheDir = GetCollectionCacheDir(collectionId);
        return Task.FromResult(GetCachedImageFiles(cacheDir).ToList());
    }

    public async Task PreCacheCollectionAsync(WallpaperCollection collection, int targetCacheCount = 10)
    {
        // A gallery pre-load and an empty-cache rotation can refill the same collection at once and
        // race over the same renames; serialize them per collection.
        var gate = RefillLocks.GetOrAdd(collection.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var cacheDir = GetCollectionCacheDir(collection.Id);
            var existingFiles = GetCachedImageFiles(cacheDir);

            if (existingFiles.Length >= targetCacheCount)
                return;

            var needed = targetCacheCount - existingFiles.Length;
            _logger.LogInformation("Cache prefill — collection: {Name}, downloading: {Count} images", collection.Name, needed);
            await DownloadRandomCloudImagesAsync(collection, needed);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> PopNextCachedImageAsync(WallpaperCollection collection)
    {
        var cached = await PopNextCachedImageInfoAsync(collection).ConfigureAwait(false);
        return cached?.FilePath;
    }

    public async Task<CachedImage?> PopNextCachedImageInfoAsync(WallpaperCollection collection)
        => await PopNextCachedImageInfoAsync(collection, _ => true).ConfigureAwait(false);

    public Task<CachedImage?> PopNextCachedImageInfoAsync(
        WallpaperCollection collection,
        Func<string, bool> isAcceptable)
    {
        var cacheDir = GetCollectionCacheDir(collection.Id);
        var allCachedFiles = GetCachedImageFiles(cacheDir);
        if (allCachedFiles.Length == 0)
        {
            bool hasCloudFolders = collection.Folders?.Any(f => f.IsActive && f.Type != StorageType.Local) == true;
            if (!hasCloudFolders)
                return Task.FromResult<CachedImage?>(null);

            bool prefillStarted = _refillsInProgress.TryAdd(collection.Id, true);
            if (prefillStarted)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await PreCacheCollectionAsync(collection);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Background pre-cache failed for {Id}", collection.Id);
                    }
                    finally
                    {
                        _refillsInProgress.TryRemove(collection.Id, out _);
                    }
                });
            }

            _logger.LogWarning("Cache empty — collection: {Name}, refill {State}",
                collection.Name, prefillStarted ? "started" : "already in progress");

            return Task.FromResult<CachedImage?>(null);
        }

        // The cache is a queue: a rejected candidate steps on to the next-oldest file.
        var ordered = allCachedFiles
            .Select(path => new FileInfo(path))
            .OrderBy(fi => fi.CreationTime)
            .ToList();

        var selected = SelectCachedCandidateFile(ordered, isAcceptable);

        return Task.FromResult<CachedImage?>(new CachedImage(selected.FullName, ImageIdentity.FromFilePath(selected.FullName)));
    }

    /// <summary>
    /// First acceptable file among the oldest few; if all are rejected the oldest is used anyway,
    /// since refusing to rotate would be worse than an early repeat.
    /// </summary>
    private FileInfo SelectCachedCandidateFile(List<FileInfo> ordered, Func<string, bool> isAcceptable)
    {
        int attempts = Math.Min(ordered.Count, MaxCandidateAttempts);

        for (int i = 0; i < attempts; i++)
        {
            if (isAcceptable(ordered[i].FullName))
                return ordered[i];
        }

        _logger.LogDebug("Repeat prevention relaxed — every cached picture is still inside the recent window, using the oldest");
        return ordered[0];
    }

    public Task RefillCacheQueueAsync(WallpaperCollection collection, int targetCacheCount = 10)
    {
        var cacheDir = GetCollectionCacheDir(collection.Id);
        var currentCount = GetCachedImageFiles(cacheDir).Length;

        if (currentCount < targetCacheCount)
        {
            return DownloadRandomCloudImagesAsync(collection, targetCacheCount - currentCount);
        }

        return Task.CompletedTask;
    }

    public Task DeleteCachedImageAsync(WallpaperCollection collection, string filePath)
    {
        try
        {
            var cacheDir = Path.GetFullPath(GetCollectionCacheDir(collection.Id));
            if (!cacheDir.EndsWith(Path.DirectorySeparatorChar))
                cacheDir += Path.DirectorySeparatorChar;

            var fullTarget = Path.GetFullPath(filePath);
            if (!fullTarget.StartsWith(cacheDir, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Refused to delete non-cache image path: {Path}", System.IO.Path.GetFileName(filePath));
                return Task.CompletedTask;
            }

            if (File.Exists(fullTarget))
            {
                File.Delete(fullTarget);
                _logger.LogDebug("Cache image deleted — path: {Path}", System.IO.Path.GetFileName(fullTarget));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete cached image {Path}", filePath);
        }

        bool hasCloudFolders = collection.Folders?.Any(f => f.IsActive && f.Type != StorageType.Local) == true;
        if (hasCloudFolders && _refillsInProgress.TryAdd(collection.Id, true))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RefillCacheQueueAsync(collection);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Background cache refill failed for collection {Id}", collection.Id);
                }
                finally
                {
                    _refillsInProgress.TryRemove(collection.Id, out _);
                }
            });
        }

        return Task.CompletedTask;
    }

    private async Task DownloadRandomCloudImagesAsync(WallpaperCollection collection, int count)
    {
        var activeFolders = collection.Folders?.Where(f => f.IsActive).ToList() ?? new List<FolderSource>();
        var cloudFolders = activeFolders.Where(f => f.Type != StorageType.Local).ToList();
        if (!cloudFolders.Any())
        {
            _logger.LogWarning("Cache refill skipped — collection: {Name}, no active cloud folder (folders configured: {Total}, active: {Active})",
                collection.Name, collection.Folders?.Count ?? 0, activeFolders.Count);
            return;
        }

        var folderImages = new Dictionary<FolderSource, List<string>>();
        foreach (var folder in cloudFolders)
        {
            var provider = _providerResolver.Resolve(folder.Type);
            if (provider == null)
            {
                _logger.LogWarning("No storage provider registered for {Type} — folder {Name} skipped during cache refill",
                    folder.Type, folder.Name);
                continue;
            }

            try
            {
                var ids = await provider.ListImageIdentifiersAsync(folder).ConfigureAwait(false);
                if (ids != null && ids.Any())
                {
                    folderImages[folder] = ids;
                    _logger.LogInformation("Cache refill — folder {Name} ({Type}) listed {Count} images",
                        folder.Name, folder.Type, ids.Count);
                }
                else
                {
                    _logger.LogWarning("Cache refill — folder {Name} ({Type}) listed 0 images",
                        folder.Name, folder.Type);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list files for folder {Name}", folder.Name);
            }
        }

        if (!folderImages.Any())
        {
            _logger.LogWarning("Cache refill — collection: {Name}, no image list available for any cloud folder; {Count} download(s) not attempted",
                collection.Name, count);
            return;
        }

        var cacheDir = GetCollectionCacheDir(collection.Id);
        var allCloudFoldersWithImages = folderImages.Keys.ToList();
        int downloaded = 0, alreadyCached = 0, noIdentifier = 0, failed = 0;

        for (int i = 0; i < count; i++)
        {
            var folder = allCloudFoldersWithImages[Random.Shared.Next(allCloudFoldersWithImages.Count)];
            var identifiers = folderImages[folder];
            var provider = _providerResolver.Resolve(folder.Type);

            if (provider == null || !identifiers.Any())
            {
                noIdentifier++;
                continue;
            }

            // Apply the repeat rule at download time too: the last-applied copy was deleted, so the
            // disk alone can't tell that a picture shouldn't come back yet.
            var chosenId = await SelectRemoteCandidateAsync(collection, identifiers);
            if (string.IsNullOrEmpty(chosenId))
            {
                noIdentifier++;
                continue;
            }

            var extension = Path.GetExtension(chosenId);
            if (string.IsNullOrEmpty(extension))
                extension = ".jpg";

            var localFileName = $"{ImageKey.Compute(chosenId)}{extension}";
            var targetPath = Path.Combine(cacheDir, localFileName);
            var partPath = targetPath + ".part";

            if (File.Exists(targetPath))
            {
                alreadyCached++;
                continue;
            }

            try
            {
                using var stream = await provider.DownloadImageStreamAsync(folder, chosenId);
                if (stream == null)
                {
                    failed++;
                    continue;
                }

                // Download to .part then rename, so an existing target file is always a complete one.
                using (var localStream = File.Create(partPath))
                {
                    await stream.CopyToAsync(localStream);
                    // Face detection reads the file right after; it must see complete bytes.
                    await localStream.FlushAsync();
                }

                File.Move(partPath, targetPath, overwrite: true);

                downloaded++;
                await WarmAutoFramingAsync(targetPath, chosenId, collection);
                EnforceCacheSizeLimit(cacheDir);
            }
            catch (Exception ex)
            {
                failed++;
                TryDeletePartialDownload(partPath);
                _logger.LogWarning(ex, "Failed to download image {Id} from the cloud provider", chosenId);
            }
        }

        _logger.LogInformation("Cache refill finished — collection: {Name}, downloaded: {Downloaded}, already cached: {Cached}, no candidate: {NoCandidate}, failed: {Failed}",
            collection.Name, downloaded, alreadyCached, noIdentifier, failed);
    }

    /// <summary>
    /// Only image extensions count, so half-written .part downloads neither fill the cache count
    /// nor reach the wallpaper service as broken bitmaps.
    /// </summary>
    private static string[] GetCachedImageFiles(string cacheDir)
    {
        if (!Directory.Exists(cacheDir))
            return Array.Empty<string>();

        return Directory.GetFiles(cacheDir)
            .Where(path => Screen_Painter.Services.Storage.ImageExtensions.Valid
                .Contains(Path.GetExtension(path).ToLowerInvariant()))
            .ToArray();
    }

    private static void TryDeletePartialDownload(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Still held open by the failed transfer; the next refill overwrites it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// A few random draws for an identifier not applied recently; if every draw is rejected the
    /// least recently applied picture wins.
    /// </summary>
    private async Task<string?> SelectRemoteCandidateAsync(
        WallpaperCollection collection,
        List<string> identifiers)
    {
        if (!collection.AvoidRecentRepeats || identifiers.Count == 0)
            return identifiers.Count == 0 ? null : identifiers[Random.Shared.Next(identifiers.Count)];

        int rotationWindow = AppConstants.DeduplicationRotationWindow;
        int timeWindowMinutes = AppConstants.DeduplicationTimeWindowMinutes;

        var history = await _recentHistory.GetRecentShownAsync(
            collection.Id,
            Math.Min(rotationWindow + 1, AppConstants.DeduplicationMaxEntriesPerCollection));

        if (history.Count == 0)
            return identifiers[Random.Shared.Next(identifiers.Count)];

        int attempts = Math.Min(identifiers.Count, MaxRemoteCandidateAttempts);

        for (int i = 0; i < attempts; i++)
        {
            var candidate = identifiers[Random.Shared.Next(identifiers.Count)];

            if (RepeatGuard.CanApply(
                    history,
                    ImageKey.Compute(candidate),
                    rotationWindow,
                    timeWindowMinutes,
                    AppConstants.DeduplicationMaxDistinctImages,
                    DateTime.UtcNow))
            {
                return candidate;
            }
        }

        return RepeatGuard.PickFallback(history, identifiers, ImageKey.Compute);
    }

    /// <summary>
    /// Runs face detection right after download, the only time the file and its remote id are
    /// together, and keeps inference off the apply path. Tiny files are skipped so a placeholder
    /// can't cache an empty result; failures are fine since apply detects lazily.
    /// </summary>
    private async Task WarmAutoFramingAsync(string filePath, string remoteIdentifier, WallpaperCollection collection)
    {
        if (_autoFraming == null || string.IsNullOrEmpty(remoteIdentifier))
            return;

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < MinDetectableImageBytes)
                return;

            await _autoFraming.ResolveAsync(collection, filePath, remoteIdentifier, new ImageFramingConfig())
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Auto-framing warm-up skipped for {File}", Path.GetFileName(filePath));
        }
    }

    /// <summary>
    /// Evicts oldest files across all collections until under the limit. Runs after every download
    /// (not throttled) because a download is exactly what crosses the limit.
    /// </summary>
    private void EnforceCacheSizeLimit(string cacheDir)
    {
        try
        {
            long totalSize = 0;
            var allFiles = new List<FileInfo>();
            var rootCache = Path.Combine(FileSystem.CacheDirectory, "collection_cache");

            if (Directory.Exists(rootCache))
            {
                foreach (var dir in Directory.GetDirectories(rootCache))
                {
                    foreach (var file in Directory.GetFiles(dir))
                    {
                        var fi = new FileInfo(file);
                        totalSize += fi.Length;
                        allFiles.Add(fi);
                    }
                }
            }

            if (totalSize <= AppConstants.MaxCacheSizeBytes)
                return;

            allFiles.Sort((a, b) => a.CreationTime.CompareTo(b.CreationTime));
            int evicted = 0;
            long freedBytes = 0;
            foreach (var file in allFiles)
            {
                try
                {
                    long size = file.Length;
                    file.Delete();
                    totalSize -= size;
                    freedBytes += size;
                    evicted++;
                }
                catch (IOException)
                {
                    // In use or already gone; skip it this round.
                }
                catch (UnauthorizedAccessException)
                {
                    // Keep walking instead of aborting the eviction.
                }
                if (totalSize <= AppConstants.MaxCacheSizeBytes)
                    break;
            }

            _logger.LogInformation("Cache eviction: deleted {Count} files, freed {Size}MB to stay under limit",
                evicted, freedBytes / (1024 * 1024));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cache size enforcement failed: {Message}", ex.Message);
        }
    }
}
