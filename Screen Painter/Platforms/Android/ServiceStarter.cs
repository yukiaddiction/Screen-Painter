#if ANDROID
using Android.Content;
using Android.OS;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Starts the rotation foreground service with the API-level split every caller used to repeat:
/// API 26+ requires <see cref="Context.StartForegroundService(Intent)"/>, older releases only have
/// <see cref="Context.StartService(Intent)"/>.
///
/// <para>
/// Deliberately does not catch: the receivers make different decisions when a background start is
/// refused (the watchdog records a failure and backs off, the boot receiver arms the alarm), so the
/// exception policy stays at each call site.
/// </para>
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
