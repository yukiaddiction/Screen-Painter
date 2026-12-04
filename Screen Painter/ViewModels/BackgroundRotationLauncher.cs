using System;
using System.Diagnostics;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Default <see cref="IBackgroundRotationLauncher"/>: starts the Android foreground service whenever
/// it is not currently running, or nudges a running instance to refresh its polling/timer plan immediately.
/// </summary>
public sealed class BackgroundRotationLauncher : IBackgroundRotationLauncher
{
    public void StartIfNeeded()
    {
#if ANDROID
        try
        {
            if (Platforms.Android.WallpaperForegroundService.IsRunning)
            {
                Platforms.Android.WallpaperForegroundService.NotifyConfigurationChanged();
                return;
            }

            var context = global::Android.App.Application.Context;
            Platforms.Android.ServiceStarter.Start(context);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ForegroundService Error]: {ex.Message}");
        }
#endif
    }
}
