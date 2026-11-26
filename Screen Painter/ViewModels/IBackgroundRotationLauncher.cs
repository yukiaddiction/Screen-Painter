namespace Screen_Painter.ViewModels;

/// <summary>
/// Starts whatever keeps wallpaper rotation alive while the app is backgrounded (the foreground
/// service on Android; nothing on other targets).
/// </summary>
public interface IBackgroundRotationLauncher
{
    void StartIfNeeded();
}
