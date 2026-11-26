namespace Screen_Painter.Services.Imaging;

/// <summary>
/// The wallpaper surface is always the device's natural portrait size, so measured display sizes are
/// normalized here once for both the wallpaper service and the auto-framing math.
/// </summary>
public static class WallpaperSurfaceSize
{
    public static (int width, int height) NormalizeToPortrait(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return (0, 0);

        return width > height ? (height, width) : (width, height);
    }
}
