#if ANDROID
using System;
using System.IO;
using Android.Content;
using Android.Graphics;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Shared file/content:// stream handling and EXIF pass for bitmap decoding. Sample size stays with the
/// caller on purpose: the wallpaper must cover both screen dimensions, face detection only caps the long edge.
/// </summary>
internal static class AndroidBitmapLoader
{
    /// <summary>Reports failures through <paramref name="error"/> instead of logging, so each caller keeps its own message.</summary>
    public static Stream? OpenStream(Context context, string imagePath, out Exception? error)
    {
        error = null;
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
            error = ex;
        }

        return null;
    }

    /// <summary>
    /// Bounds-only decode with the size already rotated by EXIF. <c>Opened</c> distinguishes "no stream"
    /// from a zero-size header, which the wallpaper decoder treats differently.
    /// </summary>
    public static (int Width, int Height, int Orientation, bool Opened) ReadOrientedSize(
        Context context,
        string imagePath,
        Action<Exception>? onOpenError = null)
    {
        var options = new BitmapFactory.Options { InJustDecodeBounds = true };
        using (var stream = OpenStream(context, imagePath, out var boundsError))
        {
            if (boundsError != null)
                onOpenError?.Invoke(boundsError);
            if (stream == null)
                return (0, 0, ImageOrientationRules.Normal, false);

            BitmapFactory.DecodeStream(stream, null, options);
        }

        int orientation;
        using (var stream = OpenStream(context, imagePath, out var exifError))
        {
            if (exifError != null)
                onOpenError?.Invoke(exifError);
            orientation = ImageOrientation.Read(stream);
        }

        var (orientedWidth, orientedHeight) =
            ImageOrientation.RotateSize(options.OutWidth, options.OutHeight, orientation);

        return (orientedWidth, orientedHeight, orientation, true);
    }

    /// <summary>Applies EXIF orientation; pass <paramref name="knownOrientation"/> to skip re-reading the header.</summary>
    public static Bitmap? DecodeSampled(
        Context context,
        string imagePath,
        int sampleSize,
        int? knownOrientation = null,
        Action<Exception>? onOpenError = null)
    {
        var options = new BitmapFactory.Options
        {
            InSampleSize = sampleSize,
            InPreferredConfig = Bitmap.Config.Argb8888,
            InScaled = false
        };
#pragma warning disable CA1422
        options.InDither = false;
#pragma warning restore CA1422

        Bitmap? decoded;
        using (var stream = OpenStream(context, imagePath, out var error))
        {
            if (error != null)
                onOpenError?.Invoke(error);
            if (stream == null)
                return null;

            decoded = BitmapFactory.DecodeStream(stream, null, options);
        }

        if (decoded == null)
            return null;

        int orientation = knownOrientation ?? ReadOrientation(context, imagePath, onOpenError);
        return ImageOrientation.Apply(decoded, orientation);
    }

    private static int ReadOrientation(
        Context context,
        string imagePath,
        Action<Exception>? onOpenError)
    {
        using var stream = OpenStream(context, imagePath, out var error);
        if (error != null)
            onOpenError?.Invoke(error);
        return ImageOrientation.Read(stream);
    }
}
#endif
