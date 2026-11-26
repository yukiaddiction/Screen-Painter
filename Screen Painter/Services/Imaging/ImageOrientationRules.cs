namespace Screen_Painter.Services.Imaging;

/// <summary>
/// EXIF orientation as pure arithmetic. Mirrored orientations are only rotated, never flipped,
/// which covers the cases the app actually hits.
/// </summary>
public static class ImageOrientationRules
{
    public const int Normal = 1;

    /// <summary>True for EXIF 5-8, the 90/270-degree orientations that swap width and height.</summary>
    public static bool SwapsDimensions(int orientation)
        => orientation is 5 or 6 or 7 or 8;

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
