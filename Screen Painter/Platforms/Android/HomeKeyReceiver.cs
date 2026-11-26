#if ANDROID
using System;
using Android.Content;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Detects Home presses via the "homekey" reason on ACTION_CLOSE_SYSTEM_DIALOGS and hands them to the
/// foreground service.
/// </summary>
public class HomeKeyReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent == null || context == null) return;

        if (intent.Action != Intent.ActionCloseSystemDialogs) return;

        var reason = intent.GetStringExtra("reason");
        if (reason != "homekey") return;

        var log = AndroidLog.For<HomeKeyReceiver>();
        // Fires on every Home press, so Debug keeps the log file readable.
        log.LogDebug("Home key pressed — forwarding to foreground service");

        if (!WallpaperForegroundService.NotifyHomeKeyEvent())
        {
            log.LogWarning("Home key event dropped — foreground service not running");
        }
    }
}
#endif
