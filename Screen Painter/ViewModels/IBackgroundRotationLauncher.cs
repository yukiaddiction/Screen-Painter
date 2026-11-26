namespace Screen_Painter.ViewModels;

/// <summary>
/// Starts whatever keeps wallpaper rotation alive while the app is not in the foreground. Android
/// needs the foreground service for that; the other targets have nothing to start.
/// </summary>
public interface IBackgroundRotationLauncher
{
    void StartIfNeeded();
}
