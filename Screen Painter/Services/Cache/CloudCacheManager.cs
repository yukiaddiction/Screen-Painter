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

public class CloudCacheManager : ICacheManager
{
    private readonly IEnumerable<IStorageProvider> _storageProviders;
    private readonly ILogger<CloudCacheManager> _logger;
    private readonly IAutoFramingService? _autoFraming;
    private readonly IRecentImageHistory _recentHistory;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _refillsInProgress = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> RefillLocks = new();

    /// <summary>
    /// Minimum file size worth analysing for a face. Guards against half-written downloads and
    /// placeholder files, which would otherwise poison the detection cache with an empty result.
    /// </summary>
    private const long MinDetectableImageBytes = 4 * 1024;

    /// <summary>
    /// How many candidates are tried per rotation when looking for one that is not too recent.
    /// Selection walks the cache oldest-first and downloads draw at random, so a handful of attempts
    /// is enough to step past the last few rotations without scanning the whole folder.
    /// </summary>
    private const int MaxRemoteCandidateAttempts = 5;

    /// <summary>How many cached files are examined per rotation before falling back to the oldest.</summary>
    private const int MaxCandidateAttempts = 5;

    public CloudCacheManager(
        IEnumerable<IStorageProvider> storageProviders,
        ILogger<CloudCacheManager> logger,
        IRecentImageHistory recentHistory,
        IAutoFramingService? autoFraming = null)
    {
        _storageProviders = storageProviders;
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
        // A gallery pre-load and a rotation that found the cache empty can ask for the same
        // collection at the same time. Without this they write the same files and race each other
        // over the renames, and one of them dies on a file the other just moved.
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

    public async Task<CachedImage?> PopNextCachedImageInfoAsync(
        WallpaperCollection collection,
        Func<string, bool> isAcceptable)
    {
        var cacheDir = GetCollectionCacheDir(collection.Id);
        var allCachedFiles = GetCachedImageFiles(cacheDir);
        if (allCachedFiles.Length == 0)
        {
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

            // Names the moment the collection runs dry, and says whether a refill was actually
            // started or one was already in flight. Without it the log could only show rotation
            // failing later, never the refill that did not happen.
            _logger.LogWarning("Cache empty — collection: {Name}, refill {State}",
                collection.Name, prefillStarted ? "started" : "already in progress");

            var localFolder = collection.Folders?.FirstOrDefault(f => f.IsActive && f.Type == StorageType.Local);
            if (localFolder != null)
            {
                var provider = _storageProviders.FirstOrDefault(p => p.SupportedType == StorageType.Local);
                if (provider != null)
                {
                    var files = await provider.ListImageIdentifiersAsync(localFolder);
                    if (files != null && files.Any())
                    {
                        var localPath = files[Random.Shared.Next(files.Count)];
                        return new CachedImage(localPath, ImageIdentity.FromFilePath(localPath));
                    }
                }
            }

            return null;
        }

        // Oldest first: the cache is a queue, and stepping past a rejected candidate means moving on
        // to the next-oldest file rather than hunting for a random one.
        var ordered = allCachedFiles
            .Select(path => new FileInfo(path))
            .OrderBy(fi => fi.CreationTime)
            .ToList();

        var selected = SelectCachedCandidateFile(ordered, isAcceptable);

        return new CachedImage(selected.FullName, ImageIdentity.FromFilePath(selected.FullName));
    }

    /// <summary>
    /// Walks the cache oldest-first and returns the first file the acceptance rule allows. If the
    /// rule rejects every file, the oldest one is returned anyway — the picture the cache has been
    /// holding longest is the best available answer, and refusing to rotate would be worse.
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
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                _logger.LogDebug("Cache image deleted — path: {Path}", System.IO.Path.GetFileName(filePath));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete cached image {Path}", filePath);
        }

        if (_refillsInProgress.TryAdd(collection.Id, true))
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
            // Without this the routine returns in silence and the caller never learns that a
            // collection which looks enabled is configured with nothing that can be downloaded.
            _logger.LogWarning("Cache refill skipped — collection: {Name}, no active cloud folder (folders configured: {Total}, active: {Active})",
                collection.Name, collection.Folders?.Count ?? 0, activeFolders.Count);
            return;
        }

        var folderImages = new Dictionary<FolderSource, List<string>>();
        foreach (var folder in cloudFolders)
        {
            var provider = _storageProviders.FirstOrDefault(p => p.SupportedType == folder.Type);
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
                    // The listing succeeded but produced nothing. Either the folder really is empty
                    // or the provider swallowed a failure — the provider logs which one it was.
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
            // This is the failure the rotation log cannot show: the refill is asked for pictures,
            // the folder listing answers with nothing, and the download loop below never runs.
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
            var provider = _storageProviders.FirstOrDefault(p => p.SupportedType == folder.Type);

            if (provider == null || !identifiers.Any())
            {
                noIdentifier++;
                continue;
            }

            // The picture the download lands on has to be one that has not been applied recently,
            // otherwise the cache refills itself with a picture that should not come back yet — the
            // cached copy was deleted after the last apply, so the disk alone cannot know that.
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
                    // The provider reported the reason; counting it here keeps the running total
                    // honest so a silent zero-progress refill can never happen again.
                    failed++;
                    continue;
                }

                // Written beside the final name and renamed on success. A transfer that died
                // mid-body used to leave a truncated file that looked exactly like a finished
                // download; the rename is what makes "the file exists" mean "the file is whole".
                using (var localStream = File.Create(partPath))
                {
                    await stream.CopyToAsync(localStream);
                    // Flush before anything reads the file back; MediaPipe must see complete bytes.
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
                // A transfer that dies mid-body leaves a truncated file behind; it would be served
                // as a wallpaper later, so drop it rather than keep a half picture.
                TryDeletePartialDownload(partPath);
                _logger.LogWarning(ex, "Failed to download image {Id} from the cloud provider", chosenId);
            }
        }

        _logger.LogInformation("Cache refill finished — collection: {Name}, downloaded: {Downloaded}, already cached: {Cached}, no candidate: {NoCandidate}, failed: {Failed}",
            collection.Name, downloaded, alreadyCached, noIdentifier, failed);
    }

    /// <summary>
    /// The files in a cache directory that are usable pictures. A half-written download is not a
    /// picture: counting one made the refill believe the cache was full, and handing one to the
    /// wallpaper service produced a broken bitmap.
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
            // Still held open by the failed transfer — the next refill overwrites it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Draws a remote identifier that has not been applied recently. Draws are random, so a rejected
    /// identifier is simply not drawn again rather than being excluded from a list; when every draw
    /// is rejected the picture with the oldest apply wins, and when there is no history at all the
    /// first draw is used exactly as before.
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
    /// Analyses a freshly downloaded cloud image for a face while it is still on disk beside its
    /// remote identifier.
    ///
    /// <para>
    /// This is the only moment the two are available together: the cached file is deleted after a
    /// successful apply and re-downloaded under the same name later, so the stable detection key
    /// (the remote identifier) has to be recorded now. Warming here also keeps inference out of the
    /// apply path, so applying a wallpaper stays instant. Failures are non-fatal — the apply path
    /// detects lazily on the local file if this produced nothing.
    /// </para>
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
    /// Keeps the whole cloud cache under the configured limit. Runs after every completed download:
    /// a download is exactly what can push the cache over the limit, and the removed once-a-minute
    /// throttle let a download that crossed the limit wait before anything was evicted.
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
                    // Read the size before deleting: the log used to derive "freed" from the final
                    // total, which reports the space still left under the limit, not what was freed.
                    long size = file.Length;
                    file.Delete();
                    totalSize -= size;
                    freedBytes += size;
                    evicted++;
                }
                catch (IOException)
                {
                    // File in use or already deleted — skip it this round.
                }
                catch (UnauthorizedAccessException)
                {
                    // Not ours to delete — keep walking instead of aborting the eviction.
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
