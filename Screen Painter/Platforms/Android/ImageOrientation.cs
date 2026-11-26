#if ANDROID
using System;
using System.IO;
using Android.Graphics;
using AndroidX.ExifInterface.Media;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// EXIF orientation handling: cameras store portrait photos as landscape pixels plus a tag, so without
/// this thumbnails, face detection and the wallpaper show pictures sideways.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("android")]
public static class ImageOrientation
{
    /// <summary>Reads only the header; any failure answers Normal, since "no rotation" is the safe default.</summary>
    public static int Read(Stream? stream)
    {
        if (stream == null)
            return ImageOrientationRules.Normal;

        try
        {
            var exif = new ExifInterface(stream);
            return exif.GetAttributeInt(ExifInterface.TagOrientation, ImageOrientationRules.Normal);
        }
        catch
        {
            return ImageOrientationRules.Normal;
        }
    }

    public static int ReadFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return ImageOrientationRules.Normal;

        try
        {
            using var stream = File.OpenRead(path);
            return Read(stream);
        }
        catch
        {
            return ImageOrientationRules.Normal;
        }
    }

    public static (int Width, int Height) RotateSize(int width, int height, int orientation)
        => ImageOrientationRules.ApplyToSize(width, height, orientation);

    /// <summary>
    /// Returns the bitmap the caller now owns. When rotating, the original is recycled here because
    /// holding both copies doubles peak memory on a full-size wallpaper.
    /// </summary>
    public static Bitmap Apply(Bitmap bitmap, int orientation)
    {
        float degrees = ImageOrientationRules.RotationDegrees(orientation);
        if (degrees == 0f)
            return bitmap;

        try
        {
            using var matrix = new Matrix();
            matrix.PostRotate(degrees);
            var rotated = Bitmap.CreateBitmap(bitmap, 0, 0, bitmap.Width, bitmap.Height, matrix, true);
            if (rotated == null || ReferenceEquals(rotated, bitmap))
                return bitmap;

            bitmap.Recycle();
            bitmap.Dispose();
            return rotated;
        }
        catch
        {
            return bitmap;
        }
    }
}
#endif
