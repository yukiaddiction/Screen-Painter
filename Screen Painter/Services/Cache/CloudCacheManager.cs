using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Storage;
using Screen_Painter.Models;
using Screen_Painter.Services.Imaging;
using Screen_Painter.Services.Network;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Storage;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// Per-collection sliding download cache of cloud images. Files are retained on disk after apply as
/// an offline reserve and replaced only when batched background refills succeed after fresh unshown
/// pictures drop to the low watermark.
/// </summary>
public class CloudCacheManager : ICacheManager, IDisposable
{
    private readonly IStorageProviderResolver _providerResolver;
    private readonly ILogger<CloudCacheManager> _logger;
    private readonly IAutoFramingService? _autoFraming;
    private readonly IRecentImageHistory _recentHistory;
    private readonly INetworkConnectivity? _connectivity;
    private readonly CloudRefillBackoff _backoff = new();
    private readonly ConcurrentDictionary<string, bool> _refillsInProgress = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RefillLocks = new(StringComparer.OrdinalIgnoreCase);

    private const long MinDetectableImageBytes = 4 * 1024;
    private const int MaxRemoteCandidateAttempts = 5;

    public CloudCacheManager(
        IStorageProviderResolver providerResolver,
        ILogger<CloudCacheManager> logger,
        IRecentImageHistory recentHistory,
        INetworkConnectivity? connectivity = null,
        IAutoFramingService? autoFraming = null)
    {
        _providerResolver = providerResolver;
        _logger = logger;
        _recentHistory = recentHistory;
        _connectivity = connectivity;
        _autoFraming = autoFraming;

        if (_connectivity != null)
            _connectivity.ConnectivityRestored += OnConnectivityRestored;
    }

    private void OnConnectivityRestored(object? sender, EventArgs e)
    {
        _backoff.ResetAll();
        _logger.LogInformation("Network connectivity restored — cleared cloud cache refill backoff");
    }

    public void ResetBackoff(string collectionId)
    {
        _backoff.Reset(collectionId);
    }

    private static string GetCollectionCacheDir(string collectionId)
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

    public Task PreCacheCollectionAsync(WallpaperCollection collection, int? targetCacheCount = null)
    {
        int target = ResolveTargetCount(targetCacheCount);
        return RefillCoreAsync(collection, target, enforceBackoff: false);
    }

    public Task RefillCacheQueueAsync(WallpaperCollection collection, int? targetCacheCount = null)
    {
        int target = ResolveTargetCount(targetCacheCount);
        return RefillCoreAsync(collection, target, enforceBackoff: true);
    }

    public async Task<string?> PopNextCachedImageAsync(WallpaperCollection collection)
    {
        var cached = await PopNextCachedImageInfoAsync(collection).ConfigureAwait(false);
        return cached?.FilePath;
    }

    public async Task<CachedImage?> PopNextCachedImageInfoAsync(WallpaperCollection collection)
    {
        int target = ResolveTargetCount(null);
        int lookback = Math.Max(AppConstants.DeduplicationMaxEntriesPerCollection, target * 2);
        var history = await _recentHistory.GetRecentShownAsync(collection.Id, lookback).ConfigureAwait(false);

        return await PopNextCachedImageInfoAsync(
            collection,
            history,
            collection.AvoidRecentRepeats,
            AppConstants.DeduplicationRotationWindow,
            AppConstants.DeduplicationTimeWindowMinutes,
            AppConstants.DeduplicationMaxDistinctImages).ConfigureAwait(false);
    }

    public Task<CachedImage?> PopNextCachedImageInfoAsync(
        WallpaperCollection collection,
        IReadOnlyList<ShownImage> recentHistory,
        bool avoidRecentRepeats,
        int rotationWindow,
        int timeWindowMinutes,
        int poolSize)
    {
        var cacheDir = GetCollectionCacheDir(collection.Id);
        var entries = GetCachedFileEntries(cacheDir, collection.Id);
        if (entries.Count == 0)
        {
            if (HasActiveCloudFolders(collection))
            {
                bool started = ScheduleBackgroundRefill(collection, ResolveTargetCount(null));
                _logger.LogWarning("Cache empty — collection: {Name}, refill {State}",
                    collection.Name, started ? "started" : "skipped/in-progress");
            }

            return Task.FromResult<CachedImage?>(null);
        }

        var selection = CloudCachePolicy.SelectCandidate(
            entries,
            recentHistory,
            avoidRecentRepeats,
            rotationWindow,
            timeWindowMinutes,
            poolSize,
            DateTime.UtcNow);

        if (selection == null)
            return Task.FromResult<CachedImage?>(null);

        return Task.FromResult<CachedImage?>(
            new CachedImage(selection.Selected.FilePath, selection.Selected.Key, selection.UsedFallback));
    }

    public async Task OnCachedImageAppliedAsync(WallpaperCollection collection, string filePath)
    {
        if (!HasActiveCloudFolders(collection))
            return;

        int targetCount = ResolveTargetCount(null);
        int lowWatermark = AppConstants.CacheLowWatermarkCount;

        var cacheDir = GetCollectionCacheDir(collection.Id);
        var entries = GetCachedFileEntries(cacheDir, collection.Id);
        int lookback = Math.Max(AppConstants.DeduplicationMaxEntriesPerCollection, targetCount * 2);
        var history = await _recentHistory.GetRecentShownAsync(collection.Id, lookback).ConfigureAwait(false);

        int freshCount = CloudCachePolicy.CountFresh(entries, history);
        if (!CloudCachePolicy.ShouldTriggerRefill(entries.Count, freshCount, targetCount, lowWatermark))
        {
            _logger.LogDebug("Cache watermark healthy — collection: {Name}, total: {Total}, fresh: {Fresh}, watermark: {Watermark}",
                collection.Name, entries.Count, freshCount, lowWatermark);
            return;
        }

        ScheduleBackgroundRefill(collection, targetCount);
    }

    private bool ScheduleBackgroundRefill(WallpaperCollection collection, int targetCount)
    {
        if (_connectivity is { HasNetworkConnection: false })
        {
            _logger.LogDebug("Background refill skipped (offline) — collection: {Name}", collection.Name);
            return false;
        }

        if (!_backoff.CanAttempt(collection.Id, DateTime.UtcNow))
        {
            _logger.LogDebug("Background refill skipped (backoff active) — collection: {Name}", collection.Name);
            return false;
        }

        if (!_refillsInProgress.TryAdd(collection.Id, true))
            return false;

        _ = Task.Run(async () =>
        {
            try
            {
                await RefillCoreAsync(collection, targetCount, enforceBackoff: true).ConfigureAwait(false);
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

        return true;
    }

    private async Task RefillCoreAsync(WallpaperCollection collection, int targetCount, bool enforceBackoff)
    {
        if (!HasActiveCloudFolders(collection))
            return;

        if (_connectivity is { HasNetworkConnection: false })
        {
            _logger.LogDebug("Cache refill skipped (offline) — collection: {Name}", collection.Name);
            return;
        }

        if (enforceBackoff && !_backoff.CanAttempt(collection.Id, DateTime.UtcNow))
        {
            _logger.LogDebug("Cache refill skipped (backoff active) — collection: {Name}", collection.Name);
            return;
        }

        // Serialize explicit pre-caches and background watermark refills per collection so they never
        // duplicate remote listings or race over .part -> target renames.
        var gate = RefillLocks.GetOrAdd(collection.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_connectivity is { HasNetworkConnection: false })
                return;

            if (enforceBackoff && !_backoff.CanAttempt(collection.Id, DateTime.UtcNow))
                return;

            var cacheDir = GetCollectionCacheDir(collection.Id);
            var existingEntries = GetCachedFileEntries(cacheDir, collection.Id);
            int lookback = Math.Max(AppConstants.DeduplicationMaxEntriesPerCollection, targetCount * 2);
            var history = await _recentHistory.GetRecentShownAsync(collection.Id, lookback).ConfigureAwait(false);

            int freshCount = CloudCachePolicy.CountFresh(existingEntries, history);
            int needed = CloudCachePolicy.ComputeDownloadBudget(freshCount, targetCount);

            if (needed <= 0)
                return;

            _logger.LogInformation("Cache refill — collection: {Name}, total: {Total}, fresh: {Fresh}, downloading up to: {Count}",
                collection.Name, existingEntries.Count, freshCount, needed);

            await DownloadBatchAsync(collection, cacheDir, existingEntries, history, needed, targetCount).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task DownloadBatchAsync(
        WallpaperCollection collection,
        string cacheDir,
        List<CachedFileEntry> existingEntries,
        List<ShownImage> history,
        int needed,
        int targetCount)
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
                if (ids != null && ids.Count > 0)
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

        if (folderImages.Count == 0)
        {
            var delay = _backoff.RecordFailure(collection.Id, DateTime.UtcNow);
            _logger.LogWarning("Cache refill — collection: {Name}, no image list available for any cloud folder; backing off for {Minutes:F0} min",
                collection.Name, delay.TotalMinutes);
            return;
        }

        var cachedKeys = new HashSet<string>(
            existingEntries.Select(e => e.Key).Where(k => !string.IsNullOrEmpty(k)),
            StringComparer.OrdinalIgnoreCase);

        var uncachedByFolder = new Dictionary<FolderSource, List<string>>();
        foreach (var kvp in folderImages)
        {
            var uncached = CloudCachePolicy.FilterUncachedCandidates(kvp.Value, cachedKeys, ImageKey.Compute);
            if (uncached.Count > 0)
                uncachedByFolder[kvp.Key] = uncached;
        }

        if (uncachedByFolder.Count == 0)
        {
            _backoff.RecordCatalogFullyCached(collection.Id, DateTime.UtcNow);
            _logger.LogDebug("Cache refill skipped — all remote images for {Name} are already cached locally", collection.Name);
            return;
        }

        var eligibleFolders = uncachedByFolder.Keys.ToList();
        int maxConsecutiveFailures = Math.Max(1, AppConstants.CacheMaxConsecutiveDownloadFailures);
        int downloaded = 0, failed = 0, consecutiveFailures = 0;

        for (int i = 0; i < needed && eligibleFolders.Count > 0; i++)
        {
            if (_connectivity is { HasNetworkConnection: false })
            {
                _logger.LogInformation("Cache refill paused (went offline) — collection: {Name}, downloaded: {Downloaded}",
                    collection.Name, downloaded);
                break;
            }

            var folderIndex = Random.Shared.Next(eligibleFolders.Count);
            var folder = eligibleFolders[folderIndex];
            var candidates = uncachedByFolder[folder];
            var provider = _providerResolver.Resolve(folder.Type);

            if (provider == null || candidates.Count == 0)
            {
                eligibleFolders.RemoveAt(folderIndex);
                continue;
            }

            var chosenId = SelectRemoteCandidate(collection, candidates, history);
            if (string.IsNullOrEmpty(chosenId))
            {
                eligibleFolders.RemoveAt(folderIndex);
                continue;
            }

            candidates.Remove(chosenId);
            if (candidates.Count == 0)
                eligibleFolders.RemoveAt(folderIndex);

            var stableKey = ImageKey.Compute(chosenId);
            if (cachedKeys.Contains(stableKey))
                continue;

            var extension = Path.GetExtension(chosenId);
            if (string.IsNullOrEmpty(extension))
                extension = ".jpg";

            var localFileName = $"{stableKey}{extension}";
            var targetPath = Path.Combine(cacheDir, localFileName);
            var partPath = targetPath + ".part";

            try
            {
                using var stream = await provider.DownloadImageStreamAsync(folder, chosenId).ConfigureAwait(false);
                if (stream == null)
                {
                    failed++;
                    consecutiveFailures++;
                    if (consecutiveFailures >= maxConsecutiveFailures)
                    {
                        _logger.LogWarning("Cache refill circuit-breaker tripped after {Failures} consecutive failures — collection: {Name}",
                            consecutiveFailures, collection.Name);
                        break;
                    }
                    continue;
                }

                // Download to .part then rename, so an existing target file is always complete.
                using (var localStream = File.Create(partPath))
                {
                    await stream.CopyToAsync(localStream).ConfigureAwait(false);
                    // Face detection reads the file right after; it must see complete bytes.
                    await localStream.FlushAsync().ConfigureAwait(false);
                }

                File.Move(partPath, targetPath, overwrite: true);
                File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow);

                downloaded++;
                consecutiveFailures = 0;
                cachedKeys.Add(stableKey);

                await WarmAutoFramingAsync(targetPath, stableKey, collection).ConfigureAwait(false);

                // Replace already-shown cached files only after a fresh replacement is safely on disk.
                PruneReplacedConsumedFiles(cacheDir, collection.Id, history, targetCount);
            }
            catch (Exception ex)
            {
                failed++;
                consecutiveFailures++;
                TryDeletePartialDownload(partPath);
                _logger.LogWarning(ex, "Failed to download image {Id} from the cloud provider", chosenId);

                if (consecutiveFailures >= maxConsecutiveFailures)
                {
                    _logger.LogWarning("Cache refill circuit-breaker tripped after {Failures} consecutive failures — collection: {Name}",
                        consecutiveFailures, collection.Name);
                    break;
                }
            }
        }

        if (downloaded > 0)
        {
            _backoff.RecordSuccess(collection.Id);
            EnforceCacheSizeLimit();
        }
        else if (failed > 0)
        {
            var delay = _backoff.RecordFailure(collection.Id, DateTime.UtcNow);
            _logger.LogWarning("Cache refill failed with 0 downloads — collection: {Name}, backing off for {Minutes:F0} min",
                collection.Name, delay.TotalMinutes);
        }

        _logger.LogInformation("Cache refill finished — collection: {Name}, downloaded: {Downloaded}, failed: {Failed}",
            collection.Name, downloaded, failed);
    }

    private void PruneReplacedConsumedFiles(
        string cacheDir,
        string collectionId,
        List<ShownImage> history,
        int targetCount)
    {
        var currentEntries = GetCachedFileEntries(cacheDir, collectionId);
        var toPrune = CloudCachePolicy.SelectConsumedFilesToPrune(
            currentEntries,
            history,
            targetCount,
            AppConstants.CacheMinRetainedCount);

        foreach (var entry in toPrune)
        {
            TryDeleteCacheFile(cacheDir, entry.FilePath);
        }
    }

    private void TryDeleteCacheFile(string cacheDir, string filePath)
    {
        try
        {
            var normalizedDir = Path.GetFullPath(cacheDir);
            if (!normalizedDir.EndsWith(Path.DirectorySeparatorChar))
                normalizedDir += Path.DirectorySeparatorChar;

            var fullTarget = Path.GetFullPath(filePath);
            if (!fullTarget.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning("Refused to delete non-cache image path: {Path}", Path.GetFileName(filePath));
                return;
            }

            if (File.Exists(fullTarget))
            {
                File.Delete(fullTarget);
                _logger.LogDebug("Replaced consumed cache image — path: {Path}", Path.GetFileName(fullTarget));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete replaced cached image {Path}", Path.GetFileName(filePath));
        }
    }

    private static bool HasActiveCloudFolders(WallpaperCollection collection)
        => collection?.Folders?.Any(f => f.IsActive && f.Type != StorageType.Local) == true;

    private static int ResolveTargetCount(int? requestedCount)
        => Math.Max(1, requestedCount ?? AppConstants.DefaultCacheCountPerCollection);

    private static List<CachedFileEntry> GetCachedFileEntries(string cacheDir, string collectionId)
    {
        var files = GetCachedImageFiles(cacheDir);
        var entries = new List<CachedFileEntry>(files.Length);

        for (int i = 0; i < files.Length; i++)
        {
            try
            {
                var fi = new FileInfo(files[i]);
                if (!fi.Exists)
                    continue;

                entries.Add(new CachedFileEntry(
                    fi.FullName,
                    ImageIdentity.FromFilePath(fi.FullName),
                    fi.LastWriteTimeUtc,
                    fi.Length,
                    collectionId));
            }
            catch
            {
                // Skip files vanishing concurrently.
            }
        }

        return entries;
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
    /// A few random draws for an uncached identifier not applied recently; if every draw is rejected,
    /// the least recently applied picture wins.
    /// </summary>
    private static string? SelectRemoteCandidate(
        WallpaperCollection collection,
        List<string> identifiers,
        IReadOnlyList<ShownImage> history)
    {
        if (identifiers.Count == 0)
            return null;

        if (!collection.AvoidRecentRepeats || history.Count == 0)
            return identifiers[Random.Shared.Next(identifiers.Count)];

        int rotationWindow = AppConstants.DeduplicationRotationWindow;
        int timeWindowMinutes = AppConstants.DeduplicationTimeWindowMinutes;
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
    /// Runs face/attention detection right after download using the exact hashed identity
    /// (<see cref="ImageKey.Compute"/>) that apply-time lookups derive from the cached filename,
    /// keeping inference off the apply path with 100% cache hits.
    /// </summary>
    private async Task WarmAutoFramingAsync(string filePath, string stableDetectionKey, WallpaperCollection collection)
    {
        if (_autoFraming == null || !collection.AutoFramingEnabled || string.IsNullOrEmpty(stableDetectionKey))
            return;

        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < MinDetectableImageBytes)
                return;

            await _autoFraming.ResolveAsync(collection, filePath, stableDetectionKey, new ImageFramingConfig())
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Auto-framing warm-up skipped for {File}", Path.GetFileName(filePath));
        }
    }

    /// <summary>
    /// Runs once per download batch to stay under <see cref="AppConstants.MaxCacheSizeBytes"/> while
    /// protecting each collection's offline reserve floor first.
    /// </summary>
    private void EnforceCacheSizeLimit()
    {
        try
        {
            var allFiles = new List<CachedFileEntry>();
            var rootCache = Path.Combine(FileSystem.CacheDirectory, "collection_cache");

            if (Directory.Exists(rootCache))
            {
                foreach (var dir in Directory.GetDirectories(rootCache))
                {
                    var collectionId = Path.GetFileName(dir);
                    foreach (var file in Directory.GetFiles(dir))
                    {
                        try
                        {
                            var fi = new FileInfo(file);
                            if (!fi.Exists)
                                continue;

                            allFiles.Add(new CachedFileEntry(
                                fi.FullName,
                                ImageIdentity.FromFilePath(fi.FullName),
                                fi.LastWriteTimeUtc,
                                fi.Length,
                                collectionId));
                        }
                        catch
                        {
                        }
                    }
                }
            }

            var evictions = CloudCachePolicy.SelectFilesToEvictForSizeLimit(
                allFiles,
                AppConstants.MaxCacheSizeBytes,
                AppConstants.CacheMinRetainedCount);

            if (evictions.Count == 0)
                return;

            int evicted = 0;
            long freedBytes = 0;
            foreach (var entry in evictions)
            {
                try
                {
                    if (File.Exists(entry.FilePath))
                    {
                        File.Delete(entry.FilePath);
                        freedBytes += entry.SizeBytes;
                        evicted++;
                    }
                }
                catch (IOException)
                {
                    // In use or already gone; skip it this round.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (evicted > 0)
            {
                _logger.LogInformation("Cache eviction: deleted {Count} files, freed {Size}MB to stay under limit",
                    evicted, freedBytes / (1024 * 1024));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cache size enforcement failed: {Message}", ex.Message);
        }
    }

    public void Dispose()
    {
        if (_connectivity != null)
            _connectivity.ConnectivityRestored -= OnConnectivityRestored;
    }
}
