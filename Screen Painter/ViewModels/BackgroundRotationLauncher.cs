using System;
using System.Diagnostics;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Default <see cref="IBackgroundRotationLauncher"/>: starts the Android foreground service the
/// first time a collection becomes active.
/// </summary>
public sealed class BackgroundRotationLauncher : IBackgroundRotationLauncher
{
#if ANDROID
    private static int _started;
#endif

    /// <summary>
    /// Starts the service at most once per process; a second start would only stack another
    /// OnStartCommand on the same instance.
    /// </summary>
    public void StartIfNeeded()
    {
#if ANDROID
        if (Volatile.Read(ref _started) == 1)
            return;

        try
        {
            var context = global::Android.App.Application.Context;
            var intent = new global::Android.Content.Intent(context, typeof(Platforms.Android.WallpaperForegroundService));
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                context.StartForegroundService(intent);
            }
            else
            {
                context.StartService(intent);
            }

            Volatile.Write(ref _started, 1);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ForegroundService Error]: {ex.Message}");
        }
#endif
    }
}
