using System;
using System.Diagnostics;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Default <see cref="IBackgroundRotationLauncher"/>: starts the Android foreground service the
/// first time a collection becomes active. The platform call is kept out of the view model; move it
/// to a <c>Platforms/Android</c> implementation when <c>MauiProgram</c> registers one.
/// </summary>
public sealed class BackgroundRotationLauncher : IBackgroundRotationLauncher
{
#if ANDROID
    // Starting the service twice stacks OnStartCommand invocations for the same instance, so the
    // process only needs to ask once.
    private static int _started;
#endif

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
