using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Screen_Painter.Models;
using Screen_Painter.Services.Cache;

namespace Screen_Painter.Services.Wallpaper;

public class WallpaperActionService : IWallpaperActionService
{
    private readonly IWallpaperService _wallpaperService;
    private readonly IFramingOverrideService _framingOverrides;
    private readonly IRecentImageHistory _recentHistory;
    private readonly ILogger<WallpaperActionService>? _logger;

    public WallpaperActionService(
        IWallpaperService wallpaperService,
        IFramingOverrideService framingOverrides,
        IRecentImageHistory recentHistory,
        ILogger<WallpaperActionService>? logger = null)
    {
        _wallpaperService = wallpaperService;
        _framingOverrides = framingOverrides;
        _recentHistory = recentHistory;
        _logger = logger;
    }

    public async Task<WallpaperApplyOutcome> ApplyCollectionImageAsync(
        WallpaperCollection collection,
        string? imageIdentifier)
    {
        if (collection == null || string.IsNullOrEmpty(imageIdentifier))
            return WallpaperApplyOutcome.NoImage;

        var framing = await _framingOverrides.ResolveFramingAsync(collection, imageIdentifier);
        // isUserInitiated: this path always comes from a tap, so the system chooser fallback is
        // allowed should the direct apply fail.
        bool applied = await _wallpaperService.ApplyWallpaperAsync(
            imageIdentifier, collection.Target, framing, isUserInitiated: true);

        if (!applied)
        {
            _logger?.LogWarning("Wallpaper was refused by the device — collection: {Name}", collection.Name);
            return WallpaperApplyOutcome.Failed;
        }

        // A hand-picked wallpaper joins the repeat memory too, so the automatic rotation does not
        // put the same picture straight back on screen.
        try
        {
            await _recentHistory.RecordAppliedAsync(collection.Id, imageIdentifier);
        }
        catch (Exception ex)
        {
            // The wallpaper is already on the device; failing to remember it is not a failure to
            // apply, so it must not turn into an error alert.
            _logger?.LogWarning(ex, "Failed to record the applied wallpaper for {CollectionId}", collection.Id);
        }

        return WallpaperApplyOutcome.Applied;
    }
}
