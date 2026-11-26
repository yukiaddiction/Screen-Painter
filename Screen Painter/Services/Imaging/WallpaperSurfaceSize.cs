namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The wallpaper surface is always authored in the device's natural portrait orientation, so a
/// measured display size must be normalized before use. Pure, so the wallpaper service and the
/// auto-framing math agree on the same numbers.
/// </summary>
public static class WallpaperSurfaceSize
{
    /// <summary>
    /// Normalizes a measured display size to the natural portrait wallpaper surface
    /// (width &lt;= height). Non-positive input yields <c>(0, 0)</c> so callers can bail out.
    /// </summary>
    public static (int width, int height) NormalizeToPortrait(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return (0, 0);

        return width > height ? (height, width) : (width, height);
    }
}
