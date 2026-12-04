#if ANDROID
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Graphics;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.ApplicationModel;
using Screen_Painter.Models;

namespace Screen_Painter.Platforms.Android;

/// <summary>Decodes, frames and applies wallpapers through WallpaperManager; applies are serialised process-wide.</summary>
public class WallpaperServiceAndroid : Services.Wallpaper.IWallpaperService
{
    private static readonly SemaphoreSlim WallpaperSemaphore = new(1, 1);
    private readonly ILogger<WallpaperServiceAndroid> _logger;

    public WallpaperServiceAndroid(ILogger<WallpaperServiceAndroid> logger)
    {
        _logger = logger;
    }

    public async Task<bool> ApplyWallpaperAsync(string imagePath, TargetScreen targetScreen, ImageFramingConfig framingConfig, bool skipPostApplyDelay = false, bool isUserInitiated = false)
    {
        if (string.IsNullOrEmpty(imagePath))
            return false;

        var taskResult = false;

        await WallpaperSemaphore.WaitAsync();
        try
        {
            taskResult = await Task.Run(() => ApplyWallpaperInternal(imagePath, targetScreen, framingConfig, isUserInitiated));
        }
        finally
        {
            WallpaperSemaphore.Release();
        }

        if (!skipPostApplyDelay)
        {
            await Task.Delay(AppConstants.WallpaperPostApplyDelayMs);
        }

        return taskResult;
    }

    private bool ApplyWallpaperInternal(string imagePath, TargetScreen targetScreen, ImageFramingConfig framingConfig, bool isUserInitiated)
    {
        try
        {
            // Not the current activity: holding one from this background thread caused "JNI ERROR:
            // invalid global reference" when the activity was destroyed mid-apply.
            var context = global::Android.App.Application.Context;
            var wallpaperManager = WallpaperManager.GetInstance(context);
            if (wallpaperManager == null)
                return false;

            var (screenWidth, screenHeight) = GetNaturalWallpaperSize(context);

            // Release the decoded source as soon as the frame exists; keeping it through SetBitmap
            // meant three full-screen bitmaps alive at peak (source, frame, manager's copy).
            Bitmap framedBitmap;
            using (var originalBitmap = DecodeBitmapWithSubsampling(context, imagePath, screenWidth, screenHeight))
            {
                if (originalBitmap == null)
                    return false;

                framedBitmap = ApplyDeviceFullScreenFraming(originalBitmap, framingConfig, screenWidth, screenHeight);
            }

            try
            {
                if (!SetWallpaperOnManager(wallpaperManager, framedBitmap, targetScreen))
                    return false;

                return true;
            }
            finally
            {
                framedBitmap.Recycle();
                framedBitmap.Dispose();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Wallpaper apply failed for {Target}", targetScreen);

            // Background rotations fail quietly rather than popping a chooser over whatever the user is doing.
            if (isUserInitiated)
                TryFallbackWallpaperChooser();

            return false;
        }
    }

    /// <summary>
    /// Portrait-normalised full physical display size: uses MaximumWindowMetrics (API 30+) or
    /// GetRealMetrics (API 24-29) so the wallpaper canvas matches the full screen size reported by
    /// MAUI's DeviceDisplay in AutoFramingService (Resources.DisplayMetrics omits system bars on API 30+),
    /// normalised via <see cref="Services.Imaging.WallpaperSurfaceSize"/> so auto-framing resolves the same surface.
    /// </summary>
    private static (int width, int height) GetNaturalWallpaperSize(Context context)
    {
        int width = 0;
        int height = 0;

        try
        {
            var rawService = context.GetSystemService(Context.WindowService);
            var windowManager = rawService != null
                ? global::Android.Runtime.Extensions.JavaCast<global::Android.Views.IWindowManager>(rawService)
                : null;

            if (windowManager != null)
            {
#pragma warning disable CA1416, CA1422
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    var bounds = windowManager.MaximumWindowMetrics.Bounds;
                    if (bounds.Width() > 0 && bounds.Height() > 0)
                    {
                        width = bounds.Width();
                        height = bounds.Height();
                    }
                }
                else if (windowManager.DefaultDisplay != null)
                {
                    var realMetrics = new global::Android.Util.DisplayMetrics();
                    windowManager.DefaultDisplay.GetRealMetrics(realMetrics);
                    if (realMetrics.WidthPixels > 0 && realMetrics.HeightPixels > 0)
                    {
                        width = realMetrics.WidthPixels;
                        height = realMetrics.HeightPixels;
                    }
                }
#pragma warning restore CA1416, CA1422
            }
        }
        catch
        {
            // Fall back to Resources.DisplayMetrics below.
        }

        if (width <= 0 || height <= 0)
        {
            var metrics = context.Resources?.DisplayMetrics;
            if (metrics != null && metrics.WidthPixels > 0 && metrics.HeightPixels > 0)
            {
                width = metrics.WidthPixels;
                height = metrics.HeightPixels;
            }
        }

        var natural = Services.Imaging.WallpaperSurfaceSize.NormalizeToPortrait(width, height);
        if (natural.width <= 0 || natural.height <= 0)
            return (AppConstants.FallbackDisplayWidth, AppConstants.FallbackDisplayHeight);

        return natural;
    }

    /// <summary>
    /// Never falls back to the unflagged SetBitmap on API 24+: it overwrites both screens, so a failed
    /// single-screen set would silently replace the user's other wallpaper.
    /// </summary>
    private bool SetWallpaperOnManager(WallpaperManager wallpaperManager, Bitmap bitmap, TargetScreen targetScreen)
    {
#pragma warning disable CA1416
        if (!OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            // No per-target flags below API 24: the only call sets both screens regardless of target.
            try
            {
                wallpaperManager.SetBitmap(bitmap);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SetBitmap failed on API < 24 (no per-target flags available)");
                return false;
            }
        }

        try
        {
            if (!wallpaperManager.IsWallpaperSupported || !wallpaperManager.IsSetWallpaperAllowed)
            {
                _logger.LogWarning(
                    "Wallpaper apply blocked by device policy (supported={Supported}, allowed={Allowed}) for {Target}",
                    wallpaperManager.IsWallpaperSupported,
                    wallpaperManager.IsSetWallpaperAllowed,
                    targetScreen);
                return false;
            }

            switch (targetScreen)
            {
                case TargetScreen.Home:
                    return TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.System);
                case TargetScreen.Lock:
                    return TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.Lock);
                case TargetScreen.Both:
                    try
                    {
                        int id = wallpaperManager.SetBitmap(bitmap, null, true,
                            WallpaperManagerFlags.System | WallpaperManagerFlags.Lock);
                        if (id > 0)
                            return true;

                        _logger.LogWarning(
                            "Combined System|Lock SetBitmap returned {WallpaperId}; trying each screen separately", id);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex, "Combined System|Lock SetBitmap failed; trying each screen separately");
                    }

                    bool system = TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.System);
                    bool lockScreen = TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.Lock);
                    return system && lockScreen;
                default:
                    return TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.System);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Flagged SetBitmap failed for {Target}", targetScreen);
            return false;
        }
#pragma warning restore CA1416
    }

    private bool TrySetFlagged(WallpaperManager wallpaperManager, Bitmap bitmap, WallpaperManagerFlags flags)
    {
        try
        {
#pragma warning disable CA1416
            int id = wallpaperManager.SetBitmap(bitmap, null, true, flags);
#pragma warning restore CA1416
            if (id <= 0)
            {
                _logger.LogWarning("SetBitmap({Flags}) returned {WallpaperId} (apply rejected by device)", flags, id);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SetBitmap({Flags}) failed", flags);
            return false;
        }
    }

    /// <summary>
    /// User-initiated applies only: from a background rotation, starting an activity either pops over
    /// whatever the user is doing or is silently blocked.
    /// </summary>
    private void TryFallbackWallpaperChooser()
    {
        try
        {
            var activity = Platform.CurrentActivity;
            if (activity == null)
            {
                _logger.LogDebug("Wallpaper chooser fallback skipped — app is not in the foreground");
                return;
            }

            var intent = new Intent(Intent.ActionSetWallpaper);
            intent.AddFlags(ActivityFlags.NewTask);
            activity.StartActivity(Intent.CreateChooser(intent, "Set Wallpaper via Screen Painter"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Wallpaper chooser fallback failed");
        }
    }

    /// <summary>Smallest power-of-two sample size that brings each dimension below twice its target.</summary>
    private static int CalculateInSampleSize(int width, int height, int reqWidth, int reqHeight)
    {
        int inSampleSize = 1;

        // EITHER dimension, not both: otherwise a panorama like 20000x800 decodes at full size and risks OOM.
        if (height > reqHeight || width > reqWidth)
        {
            int halfHeight = height / 2;
            int halfWidth = width / 2;

            while ((halfHeight / inSampleSize) >= reqHeight || (halfWidth / inSampleSize) >= reqWidth)
            {
                inSampleSize *= 2;
            }
        }

        return inSampleSize;
    }

    private Bitmap? DecodeBitmapWithSubsampling(Context context, string imagePath, int reqWidth, int reqHeight)
    {
        try
        {
            // Sample size is computed on the EXIF-rotated size, since rotating upright swaps the sides.
            var (orientedWidth, orientedHeight, orientation, opened) =
                AndroidBitmapLoader.ReadOrientedSize(context, imagePath,
                    ex => _logger.LogDebug(ex, "Could not open the wallpaper image stream"));
            if (!opened)
                return null;

            int sampleSize = CalculateInSampleSize(orientedWidth, orientedHeight, reqWidth, reqHeight);
            return AndroidBitmapLoader.DecodeSampled(context, imagePath, sampleSize, orientation,
                ex => _logger.LogDebug(ex, "Could not open the wallpaper image stream"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not decode the wallpaper image");
            return null;
        }
    }

    /// <summary>Renders the source onto a screen-sized black canvas using centre-crop plus the user's zoom and offset.</summary>
    private static Bitmap ApplyDeviceFullScreenFraming(Bitmap source, ImageFramingConfig config, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0) targetWidth = source.Width;
        if (targetHeight <= 0) targetHeight = source.Height;

        var bitmap = Bitmap.CreateBitmap(targetWidth, targetHeight, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(bitmap);
        using var paint = new global::Android.Graphics.Paint { AntiAlias = true, FilterBitmap = true, Dither = true };
        using var matrix = new Matrix();

        canvas.DrawColor(global::Android.Graphics.Color.Black);

        // Cover scale: the larger axis ratio makes the image fill the screen with no bars.
        float scaleX = (float)targetWidth / source.Width;
        float scaleY = (float)targetHeight / source.Height;
        float baseScale = Math.Max(scaleX, scaleY);

        // Non-finite or sub-1 zoom means "no zoom" (as in the framing calculator); a NaN would reach
        // Skia as a NaN matrix and render nothing.
        float userScale = double.IsFinite(config.Scale) && config.Scale > 1.0 ? (float)config.Scale : 1f;
        float finalScale = baseScale * userScale;

        // Centre the scaled image, then shift by the user's pixel offset.
        float dx = (targetWidth - (source.Width * finalScale)) / 2f + (float)config.OffsetX;
        float dy = (targetHeight - (source.Height * finalScale)) / 2f + (float)config.OffsetY;

        matrix.PostScale(finalScale, finalScale);
        matrix.PostTranslate(dx, dy);

        canvas.DrawBitmap(source, matrix, paint);
        return bitmap;
    }
}
#endif
