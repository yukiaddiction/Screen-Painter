namespace Screen_Painter.Services.Imaging;

/// <summary>
/// EXIF orientation as pure arithmetic: which orientations turn the stored pixels sideways, and how
/// far a decoded bitmap must be rotated so the camera's picture displays upright.
///
/// <para>
/// Platform-free so the Android helper and the unit tests share one definition. Rotations 5 and 7 are
/// also mirrored by definition; this rule set only rotates them, which is the case the app hits.
/// </para>
/// </summary>
public static class ImageOrientationRules
{
    /// <summary>EXIF orientation 1: stored upright, no transform needed.</summary>
    public const int Normal = 1;

    /// <summary>True when the orientation swaps the bitmap's sides (the 90 and 270 degree values).</summary>
    public static bool SwapsDimensions(int orientation)
        => orientation is 5 or 6 or 7 or 8;

    /// <summary>The picture's display size once its orientation is applied.</summary>
    public static (int Width, int Height) ApplyToSize(int width, int height, int orientation)
        => SwapsDimensions(orientation) ? (height, width) : (width, height);

    /// <summary>Clockwise rotation, in degrees, that puts the stored pixels upright.</summary>
    public static float RotationDegrees(int orientation) => orientation switch
    {
        3 or 4 => 180f,
        5 or 6 => 90f,
        7 or 8 => 270f,
        _ => 0f
    };
}
