#if ANDROID
using Android.Content;
using Microsoft.Extensions.Logging;

namespace Screen_Painter.Platforms.Android;

public enum ScreenEventKind
{
    ScreenOff,
    ScreenOn,
    UserPresent
}

/// <summary>
/// Forwards screen-off / screen-on / user-present events to the foreground service so the possibly
/// slow wallpaper work runs outside a receiver's ~10s limit and can't cause an ANR.
/// </summary>
public class ScreenAwakeReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent == null || context == null) return;

        ScreenEventKind kind;
        if (intent.Action == Intent.ActionScreenOff)
            kind = ScreenEventKind.ScreenOff;
        else if (intent.Action == Intent.ActionScreenOn)
            kind = ScreenEventKind.ScreenOn;
        else if (intent.Action == Intent.ActionUserPresent)
            kind = ScreenEventKind.UserPresent;
        else
            return;

        var log = AndroidLog.For<ScreenAwakeReceiver>();
        // Fires on every screen transition, so Debug keeps the log file readable.
        log.LogDebug("Screen event: {Event}", kind);

        if (!WallpaperForegroundService.NotifyScreenEvent(kind))
        {
            log.LogWarning("Screen event {Event} dropped — foreground service not running", kind);
        }
    }
}
#endif
