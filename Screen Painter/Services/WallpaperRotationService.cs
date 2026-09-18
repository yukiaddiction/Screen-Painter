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
    Task RotateCollectionWallpaperAsync(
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

    /// <summary>
    /// How many cached pictures are examined per rotation when looking for one that is not too
    /// recent. Selection takes the oldest cached file, so a small cap is enough to step past the
    /// last few rotations without turning the choice into a scan of the whole cache.
    /// </summary>
    private const int MaxCandidateAttempts = 5;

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

    public async Task RotateCollectionWallpaperAsync(
        WallpaperCollection collection,
        TargetScreen target,
        bool fastApply = false)
    {
        var repeatDecision = await ResolveRepeatDecisionAsync(collection);
        string? nextImagePath = null;
        bool isCached = false;
        bool usedFallback = false;

        var cached = await _cacheManager.PopNextCachedImageInfoAsync(
            collection,
            filePath => RepeatGuard.CanApply(
                repeatDecision.History,
                ImageIdentity.FromFilePath(filePath),
                repeatDecision.RotationWindow,
                repeatDecision.TimeWindowMinutes,
                repeatDecision.PoolSize,
                System.DateTime.UtcNow));

        if (cached != null && !string.IsNullOrEmpty(cached.FilePath))
        {
            nextImagePath = cached.FilePath;
            isCached = true;
        }

        if (string.IsNullOrEmpty(nextImagePath) && collection.Folders != null)
        {
            var localProvider = _providerResolver.ResolveLocal();
            if (localProvider != null)
            {
                foreach (var folder in collection.Folders)
                {
                    if (folder.Type != StorageType.Local) continue;
                    var files = await localProvider.ListImageIdentifiersAsync(folder);
                    if (files != null && files.Any())
                    {
                        var pick = SelectLocalCandidate(files, repeatDecision);
                        nextImagePath = pick.Path;
                        usedFallback = pick.UsedFallback;
                        break;
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(nextImagePath))
        {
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

            if (success && isCached)
            {
                await _cacheManager.DeleteCachedImageAsync(collection, nextImagePath);
            }
            else if (!success)
            {
                _logger.LogWarning("Wallpaper apply failed — collection: {Name}, target: {Target}", collection.Name, target);
            }

            if (success)
            {
                // Remembered only after the wallpaper service confirms it, and remembered from the
                // local path — the cached file is deleted a line above, so this is the last moment
                // the identity can be derived from it.
                await _recentHistory.RecordAppliedAsync(collection.Id, nextImagePath);
            }
        }
        else
        {
            _logger.LogWarning("No image found for rotation — collection: {Name}, target: {Target}", collection.Name, target);
        }
    }

    /// <summary>
    /// Picks a picture from a local folder, stepping past the ones shown too recently. When every
    /// candidate is still inside the window the least recently shown one is used instead, so a
    /// folder too small to satisfy the rule keeps rotating rather than stopping.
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

    /// <summary>
    /// Reads one collection's repeat-prevention settings and the pictures it must avoid. Read once
    /// per rotation so every picture considered during that rotation is judged against the same
    /// snapshot.
    /// </summary>
    private async Task<RepeatDecision> ResolveRepeatDecisionAsync(WallpaperCollection collection)
    {
        if (!collection.AvoidRecentRepeats)
            return RepeatDecision.Inactive;

        int rotationWindow = AppConstants.DeduplicationRotationWindow;
        int timeWindowMinutes = AppConstants.DeduplicationTimeWindowMinutes;

        // The rotation rule clamps its window to the size of the pool, so a picture further back than
        // that can never block anything and does not need to be read.
        int lookback = System.Math.Min(
            rotationWindow + 1,
            AppConstants.DeduplicationMaxEntriesPerCollection);

        var history = await _recentHistory.GetRecentShownAsync(collection.Id, lookback);

        return new RepeatDecision(
            true,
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
