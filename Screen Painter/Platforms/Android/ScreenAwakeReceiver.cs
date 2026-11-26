#if ANDROID
using System;
using Android.Content;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Forwards screen-off / user-present events to the foreground service so the possibly slow wallpaper
/// work runs outside a receiver's ~10s limit and can't cause an ANR.
/// </summary>
public class ScreenAwakeReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent == null || context == null) return;

        bool isScreenOff = intent.Action == Intent.ActionScreenOff;
        bool isUserPresent = intent.Action == Intent.ActionUserPresent;

        if (!isScreenOff && !isUserPresent) return;

        var log = AndroidLog.For<ScreenAwakeReceiver>();
        // Fires on every screen off/on, so Debug keeps the log file readable.
        log.LogDebug("Screen event: {Event}", isScreenOff ? "ScreenOff" : "UserPresent");

        if (!WallpaperForegroundService.NotifyScreenEvent(isScreenOff))
        {
            log.LogWarning("Screen event dropped — foreground service not running");
        }
    }
}
#endif
