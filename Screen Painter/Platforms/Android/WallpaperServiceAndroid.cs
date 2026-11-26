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
            // Application.Context, not the current activity: this runs on a background thread and
            // is called by the foreground service. Holding an activity reference from there is how
            // the logcat "JNI ERROR: invalid global reference" appeared when the activity was
            // destroyed mid-apply.
            var context = global::Android.App.Application.Context;
            var wallpaperManager = WallpaperManager.GetInstance(context);
            if (wallpaperManager == null)
                return false;

            // The wallpaper surface (launcher + lock screen) is authored in the
            // device's natural portrait orientation. DisplayMetrics reflects the
            // CURRENT orientation, which can be landscape while a landscape-locked
            // app is foregrounded — using it directly would produce a landscape
            // bitmap that overflows when the user returns to a portrait screen.
            var (screenWidth, screenHeight) = GetNaturalWallpaperSize(context);

            // Only the full-screen frame has to stay alive until the wallpaper manager has taken
            // its copy: the decoded source is released the moment the frame exists. Holding both
            // through SetBitmap kept a decoded picture, the frame and the manager's own copy of the
            // frame alive together — three full-screen bitmaps at the peak of an apply.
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

            // Only an explicit user action may open the system chooser. A background rotation must
            // fail quietly instead of dropping a window on top of whatever the user is doing.
            if (isUserInitiated)
                TryFallbackWallpaperChooser();

            return false;
        }
    }

    /// <summary>
    /// Returns the display size normalized to the natural portrait orientation
    /// (width &lt;= height). DisplayMetrics exposes the current orientation, which may
    /// be landscape while a landscape-locked app is in the foreground; wallpaper
    /// bitmaps must always be authored in portrait to match the launcher/lock-screen
    /// wallpaper surface. The normalization rule itself lives in
    /// <see cref="Services.Imaging.WallpaperSurfaceSize"/> so the auto-framing math
    /// resolves exactly the same surface this bitmap is authored for.
    /// </summary>
    private static (int width, int height) GetNaturalWallpaperSize(Context context)
    {
        int width = AppConstants.FallbackDisplayWidth;
        int height = AppConstants.FallbackDisplayHeight;

        var metrics = context.Resources?.DisplayMetrics;
        if (metrics != null && metrics.WidthPixels > 0 && metrics.HeightPixels > 0)
        {
            width = metrics.WidthPixels;
            height = metrics.HeightPixels;
        }

        // Normalize to portrait so a landscape configuration cannot produce an
        // overflowing wallpaper bitmap.
        var natural = Services.Imaging.WallpaperSurfaceSize.NormalizeToPortrait(width, height);
        if (natural.width <= 0 || natural.height <= 0)
            return (AppConstants.FallbackDisplayWidth, AppConstants.FallbackDisplayHeight);

        return natural;
    }

    private bool SetWallpaperOnManager(WallpaperManager wallpaperManager, Bitmap bitmap, TargetScreen targetScreen)
    {
#pragma warning disable CA1416
        if (!OperatingSystem.IsAndroidVersionAtLeast(24))
        {
            // Below API 24 there are no per-target flags; the unflagged call is the only one that
            // exists and it sets both screens. Callers asking for a single screen cannot be honoured.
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
            switch (targetScreen)
            {
                case TargetScreen.Home:
                    wallpaperManager.SetBitmap(bitmap, null, true, WallpaperManagerFlags.System);
                    return true;
                case TargetScreen.Lock:
                    wallpaperManager.SetBitmap(bitmap, null, true, WallpaperManagerFlags.Lock);
                    return true;
                case TargetScreen.Both:
                    try
                    {
                        wallpaperManager.SetBitmap(bitmap, null, true,
                            WallpaperManagerFlags.System | WallpaperManagerFlags.Lock);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex, "Combined System|Lock SetBitmap failed; trying each screen separately");

                        bool system = TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.System);
                        bool lockScreen = TrySetFlagged(wallpaperManager, bitmap, WallpaperManagerFlags.Lock);
                        return system && lockScreen;
                    }
                default:
                    wallpaperManager.SetBitmap(bitmap, null, true, WallpaperManagerFlags.System);
                    return true;
            }
        }
        catch (Exception ex)
        {
            // Deliberately no unflagged SetBitmap fallback: that call overwrites BOTH screens, so a
            // failure to set one screen would silently replace the other one too. Reporting the
            // failure is honest; overwriting a wallpaper the user chose is not.
            _logger.LogWarning(ex, "Flagged SetBitmap failed for {Target}", targetScreen);
            return false;
        }
#pragma warning restore CA1416
    }

    private bool TrySetFlagged(WallpaperManager wallpaperManager, Bitmap bitmap, WallpaperManagerFlags flags)
    {
        try
        {
            wallpaperManager.SetBitmap(bitmap, null, true, flags);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SetBitmap({Flags}) failed", flags);
            return false;
        }
    }

    /// <summary>
    /// Opens the system wallpaper chooser. Only ever called for an explicit user action: starting
    /// an activity from a background rotation pops a window over whatever the user was doing (or is
    /// silently blocked), which is why it is no longer a fallback for the automatic path.
    /// </summary>
    private void TryFallbackWallpaperChooser()
    {
        try
        {
            var activity = Platform.CurrentActivity;
            if (activity == null)
            {
                // No foreground activity: there is nobody to show a chooser to.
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

    private static int CalculateInSampleSize(int width, int height, int reqWidth, int reqHeight)
    {
        int inSampleSize = 1;

        // Downscale if EITHER dimension exceeds the target. Using the original
        // both-dimensions condition would decode a panoramic (e.g. 20000x800)
        // image at full resolution and risk OutOfMemoryError.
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
            var options = new BitmapFactory.Options { InJustDecodeBounds = true };
            using (var stream = OpenStream(context, imagePath))
            {
                if (stream == null) return null;
                BitmapFactory.DecodeStream(stream, null, options);
            }

            // EXIF orientation is applied after decoding, so the sampling budget must be chosen for
            // the size the bitmap will actually have: a portrait photo stored as landscape pixels
            // swaps its sides when it is rotated upright.
            int orientation;
            using (var stream = OpenStream(context, imagePath))
            {
                orientation = ImageOrientation.Read(stream);
            }

            var (orientedWidth, orientedHeight) =
                ImageOrientation.RotateSize(options.OutWidth, options.OutHeight, orientation);

            options.InSampleSize = CalculateInSampleSize(orientedWidth, orientedHeight, reqWidth, reqHeight);
            options.InJustDecodeBounds = false;
            options.InPreferredConfig = Bitmap.Config.Argb8888;
            options.InScaled = false;
#pragma warning disable CA1422
            options.InDither = false;
#pragma warning restore CA1422

            using (var stream = OpenStream(context, imagePath))
            {
                if (stream == null) return null;
                var decoded = BitmapFactory.DecodeStream(stream, null, options);
                return decoded == null ? null : ImageOrientation.Apply(decoded, orientation);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not decode the wallpaper image");
            return null;
        }
    }

    private Stream? OpenStream(Context context, string imagePath)
    {
        try
        {
            if (imagePath.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = global::Android.Net.Uri.Parse(imagePath);
                if (uri != null)
                {
                    return context.ContentResolver?.OpenInputStream(uri);
                }
            }

            if (File.Exists(imagePath))
            {
                return File.OpenRead(imagePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not open the wallpaper image stream");
        }

        return null;
    }

    private static Bitmap ApplyDeviceFullScreenFraming(Bitmap source, ImageFramingConfig config, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0) targetWidth = source.Width;
        if (targetHeight <= 0) targetHeight = source.Height;

        var bitmap = Bitmap.CreateBitmap(targetWidth, targetHeight, Bitmap.Config.Argb8888!);
        using var canvas = new Canvas(bitmap);
        using var paint = new global::Android.Graphics.Paint { AntiAlias = true, FilterBitmap = true, Dither = true };
        using var matrix = new Matrix();

        canvas.DrawColor(global::Android.Graphics.Color.Black);

        float scaleX = (float)targetWidth / source.Width;
        float scaleY = (float)targetHeight / source.Height;
        float baseScale = Math.Max(scaleX, scaleY);

        // Same rule as the calculator: a non-finite or sub-1 zoom means "no zoom". A NaN here
        // reaches Skia as a NaN matrix and renders nothing at all.
        float userScale = double.IsFinite(config.Scale) && config.Scale > 1.0 ? (float)config.Scale : 1f;
        float finalScale = baseScale * userScale;

        float dx = (targetWidth - (source.Width * finalScale)) / 2f + (float)config.OffsetX;
        float dy = (targetHeight - (source.Height * finalScale)) / 2f + (float)config.OffsetY;

        matrix.PostScale(finalScale, finalScale);
        matrix.PostTranslate(dx, dy);

        canvas.DrawBitmap(source, matrix, paint);
        return bitmap;
    }
}
#endif
