using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Screen_Painter.Models;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Imaging;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Storage;
using Screen_Painter.Services.Wallpaper;

namespace Screen_Painter.Services;

public interface IWallpaperRotationService
{
    /// <summary>Returns true only when an image was selected and successfully applied to the device.</summary>
    Task<bool> RotateCollectionWallpaperAsync(
        WallpaperCollection collection,
        TargetScreen target,
        bool fastApply = false);
}

public class WallpaperRotationService : IWallpaperRotationService
{
    private readonly IWallpaperService _wallpaperService;
    private readonly ICacheManager _cacheManager;
    private readonly IStorageProviderResolver _providerResolver;
    private readonly IFramingOverrideService _framingOverrides;
    private readonly IRecentImageHistory _recentHistory;
    private readonly ILogger<WallpaperRotationService> _logger;

    public WallpaperRotationService(
        IWallpaperService wallpaperService,
        ICacheManager cacheManager,
        IStorageProviderResolver providerResolver,
        IFramingOverrideService framingOverrides,
        IRecentImageHistory recentHistory,
        ILogger<WallpaperRotationService> logger)
    {
        _wallpaperService = wallpaperService;
        _cacheManager = cacheManager;
        _providerResolver = providerResolver;
        _framingOverrides = framingOverrides;
        _recentHistory = recentHistory;
        _logger = logger;
    }

    /// <summary>
    /// Applies the next image that passes the repeat rule from cloud cache and/or active local folders.
    /// Cached cloud files are kept on disk as an offline reserve and replaced only when a watermarked
    /// refill succeeds; only successful applies are recorded as shown.
    /// </summary>
    public async Task<bool> RotateCollectionWallpaperAsync(
        WallpaperCollection collection,
        TargetScreen target,
        bool fastApply = false)
    {
        var repeatDecision = await ResolveRepeatDecisionAsync(collection);
        string? nextImagePath = null;
        bool isCached = false;
        bool usedFallback = false;

        var activeFolders = collection.Folders?.Where(f => f.IsActive).ToList() ?? new List<FolderSource>();
        var activeLocalFolders = activeFolders.Where(f => f.Type == StorageType.Local).ToList();
        var activeCloudCount = activeFolders.Count - activeLocalFolders.Count;

        bool preferCloudFirst = activeCloudCount > 0 &&
            (activeLocalFolders.Count == 0 ||
             System.Random.Shared.Next(activeCloudCount + activeLocalFolders.Count) < activeCloudCount);

        if (preferCloudFirst)
        {
            var cached = await TryPopCachedCloudImageAsync(collection, repeatDecision);
            if (cached != null)
            {
                nextImagePath = cached.FilePath;
                isCached = true;
                usedFallback = cached.UsedFallback;
            }
        }

        if (string.IsNullOrEmpty(nextImagePath) && activeLocalFolders.Count > 0)
        {
            var localPick = await TryPickLocalImageAsync(activeLocalFolders, repeatDecision);
            if (localPick != null)
            {
                nextImagePath = localPick.Path;
                usedFallback = localPick.UsedFallback;
            }
        }

        if (string.IsNullOrEmpty(nextImagePath) && !preferCloudFirst && activeCloudCount > 0)
        {
            var cached = await TryPopCachedCloudImageAsync(collection, repeatDecision);
            if (cached != null)
            {
                nextImagePath = cached.FilePath;
                isCached = true;
                usedFallback = cached.UsedFallback;
            }
        }

        if (string.IsNullOrEmpty(nextImagePath))
        {
            _logger.LogWarning("No image found for rotation — collection: {Name}, target: {Target}", collection.Name, target);
            return false;
        }

        var source = isCached ? "cache" : "local";
        _logger.LogInformation("Wallpaper rotation — collection: {Name}, target: {Target}, source: {Source}, image: {Path}",
            collection.Name, target, source, System.IO.Path.GetFileName(nextImagePath));

        if (usedFallback)
        {
            _logger.LogInformation("Repeat prevention relaxed — every picture was still inside the recent window, falling back to the oldest one. collection: {Name}",
                collection.Name);
        }

        var framing = await _framingOverrides.ResolveFramingAsync(
            collection,
            nextImagePath,
            isCached ? null : ImageIdentity.FromFilePath(nextImagePath));
        var success = await _wallpaperService.ApplyWallpaperAsync(nextImagePath, target, framing, fastApply);

        if (success)
        {
            // Record applied history first so watermark calculation sees this file as consumed.
            await _recentHistory.RecordAppliedAsync(collection.Id, nextImagePath);

            if (isCached)
            {
                await _cacheManager.OnCachedImageAppliedAsync(collection, nextImagePath);
            }
        }
        else
        {
            _logger.LogWarning("Wallpaper apply failed — collection: {Name}, target: {Target}", collection.Name, target);
        }

        return success;
    }

    private async Task<CachedImage?> TryPopCachedCloudImageAsync(
        WallpaperCollection collection,
        RepeatDecision repeatDecision)
    {
        var cached = await _cacheManager.PopNextCachedImageInfoAsync(
            collection,
            repeatDecision.History,
            repeatDecision.IsActive,
            repeatDecision.RotationWindow,
            repeatDecision.TimeWindowMinutes,
            repeatDecision.PoolSize);

        return cached != null && !string.IsNullOrEmpty(cached.FilePath) ? cached : null;
    }

    private async Task<LocalCandidate?> TryPickLocalImageAsync(
        List<FolderSource> activeLocalFolders,
        RepeatDecision repeatDecision)
    {
        var localProvider = _providerResolver.ResolveLocal();
        if (localProvider == null)
            return null;

        var pooledFiles = new List<string>();
        foreach (var folder in activeLocalFolders)
        {
            var files = await localProvider.ListImageIdentifiersAsync(folder);
            if (files != null && files.Count > 0)
                pooledFiles.AddRange(files);
        }

        if (pooledFiles.Count == 0)
            return null;

        return SelectLocalCandidate(pooledFiles, repeatDecision);
    }

    /// <summary>
    /// Random pick among pictures not shown too recently; if none qualify, the least recently shown
    /// one is used so a folder too small for the rule keeps rotating instead of stopping.
    /// </summary>
    private LocalCandidate SelectLocalCandidate(
        IReadOnlyList<string> files,
        RepeatDecision decision)
    {
        if (!decision.IsActive || decision.History.Count == 0)
            return new LocalCandidate(files[System.Random.Shared.Next(files.Count)], false);

        var eligible = new List<string>();
        for (int i = 0; i < files.Count; i++)
        {
            if (RepeatGuard.CanApply(
                    decision.History,
                    ImageIdentity.FromFilePath(files[i]),
                    decision.RotationWindow,
                    decision.TimeWindowMinutes,
                    decision.PoolSize,
                    System.DateTime.UtcNow))
            {
                eligible.Add(files[i]);
            }
        }

        if (eligible.Count > 0)
            return new LocalCandidate(eligible[System.Random.Shared.Next(eligible.Count)], false);

        var fallback = RepeatGuard.PickFallback(
            decision.History,
            files,
            ImageIdentity.FromFilePath);

        return new LocalCandidate(
            fallback ?? files[System.Random.Shared.Next(files.Count)],
            true);
    }

    /// <summary>Read once per rotation so every candidate is judged against the same history snapshot.</summary>
    private async Task<RepeatDecision> ResolveRepeatDecisionAsync(WallpaperCollection collection)
    {
        int rotationWindow = AppConstants.DeduplicationRotationWindow;
        int timeWindowMinutes = AppConstants.DeduplicationTimeWindowMinutes;

        // Read enough entries to cover both the repeat window and the rolling cloud cache reserve,
        // so fresh-first selection and offline least-recently-shown cycling stay accurate even if
        // AvoidRecentRepeats is toggled off.
        int lookback = System.Math.Max(
            AppConstants.DeduplicationMaxEntriesPerCollection,
            AppConstants.DefaultCacheCountPerCollection * 2);

        var history = await _recentHistory.GetRecentShownAsync(collection.Id, lookback);

        return new RepeatDecision(
            collection.AvoidRecentRepeats,
            history,
            rotationWindow,
            timeWindowMinutes,
            AppConstants.DeduplicationMaxDistinctImages);
    }

    private sealed class LocalCandidate
    {
        public LocalCandidate(string path, bool usedFallback)
        {
            Path = path;
            UsedFallback = usedFallback;
        }

        public string Path { get; }

        public bool UsedFallback { get; }
    }

    private sealed class RepeatDecision
    {
        public static readonly RepeatDecision Inactive =
            new(false, new List<ShownImage>(), 0, 0, 0);

        public RepeatDecision(
            bool isActive,
            List<ShownImage> history,
            int rotationWindow,
            int timeWindowMinutes,
            int poolSize)
        {
            IsActive = isActive;
            History = history;
            RotationWindow = rotationWindow;
            TimeWindowMinutes = timeWindowMinutes;
            PoolSize = poolSize;
        }

        public bool IsActive { get; }

        public List<ShownImage> History { get; }

        public int RotationWindow { get; }

        public int TimeWindowMinutes { get; }

        public int PoolSize { get; }
    }
}
