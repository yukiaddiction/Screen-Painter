#if ANDROID
using System;
using System.IO;
using Android.Content;
using Android.Graphics;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// The shared Android bitmap pipeline: open a file or <c>content://</c> stream, read the bounds and
/// EXIF orientation, then decode with a caller-chosen sample size.
///
/// <para>
/// The two callers choose their sample size differently on purpose — the wallpaper decoder must
/// keep both screen dimensions covered, while face detection only caps the long edge — so that
/// decision stays with the caller. What is shared is the stream handling and the EXIF pass, which
/// were copied byte-for-byte into both classes.
/// </para>
/// </summary>
internal static class AndroidBitmapLoader
{
    /// <summary>
    /// Opens a picture stream. Exceptions are reported through <paramref name="error"/> rather than
    /// logged here, because each caller has its own existing debug message.
    /// </summary>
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
    /// Bounds-only decode plus the EXIF orientation. <c>Opened</c> says whether the source could be
    /// opened at all, which the wallpaper decoder needs to keep its old "no stream, no attempt"
    /// path even when the header reports a zero size.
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

    /// <summary>
    /// Decodes with <paramref name="sampleSize"/> and applies EXIF orientation. When the orientation
    /// is already known it is passed in; otherwise the header is read after decoding, which is the
    /// order the face detector has always used.
    /// </summary>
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
