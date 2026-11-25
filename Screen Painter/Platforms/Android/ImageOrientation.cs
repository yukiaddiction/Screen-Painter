#if ANDROID
using System;
using System.IO;
using Android.Graphics;
using AndroidX.ExifInterface.Media;
using Screen_Painter.Services.Imaging;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Reads the EXIF orientation tag and applies its rotation to a decoded bitmap. Phone cameras store
/// portrait photos as landscape pixels plus an orientation tag, so without this the gallery
/// thumbnails, the face detector and the applied wallpaper all showed the picture on its side.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("android")]
public static class ImageOrientation
{
    /// <summary>
    /// Orientation of the picture behind <paramref name="stream"/>, without decoding pixels.
    /// A missing tag, a closed stream and an unreadable header all answer
    /// <see cref="ImageOrientationRules.Normal"/>: "no rotation needed" is the safe default.
    /// </summary>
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

    /// <summary>Orientation of a picture file, or <see cref="ImageOrientationRules.Normal"/>.</summary>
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

    /// <summary>The display size of a picture, accounting for the swap its orientation causes.</summary>
    public static (int Width, int Height) RotateSize(int width, int height, int orientation)
        => ImageOrientationRules.ApplyToSize(width, height, orientation);

    /// <summary>
    /// Rotates <paramref name="bitmap"/> upright and returns the bitmap the caller must own. When a
    /// rotation is needed the original is recycled here, because holding both copies doubles peak
    /// memory on a full-size wallpaper.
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
