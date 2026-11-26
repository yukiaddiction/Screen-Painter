#if ANDROID
using Android.Content;
using Android.OS;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Starts the foreground service (StartForegroundService on API 26+). Deliberately doesn't catch:
/// each caller handles a refused background start differently (watchdog backs off, boot arms the alarm).
/// </summary>
internal static class ServiceStarter
{
    public static void Start(Context context)
    {
        var intent = new Intent(context, typeof(WallpaperForegroundService));
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
    }
}
#endif
