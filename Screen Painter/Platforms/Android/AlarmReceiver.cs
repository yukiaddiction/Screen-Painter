#if ANDROID
using System;
using System.Linq;
using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services.Scheduling;

namespace Screen_Painter.Platforms.Android;

[BroadcastReceiver(Enabled = true, Exported = false)]
public class AlarmReceiver : BroadcastReceiver
{
    private const long DefaultAlarmIntervalMs = 15 * 60 * 1000;
    private const long RetryAlarmIntervalMs = 5 * 60 * 1000;
    private const long MaxRetryAlarmIntervalMs = 60 * 60 * 1000;

    /// <summary>
    /// How many consecutive start failures the watchdog tolerates before it stops. Without a
    /// limit the 5-minute retry ran forever: on a device where a background foreground-service
    /// start is simply not allowed the app re-armed its own alarm every five minutes for as long
    /// as the collection stayed enabled, waking the device to fail.
    /// </summary>
    public const int MaxConsecutiveStartFailures = 5;

    private const string FailureCountKey = "AlarmReceiver.ConsecutiveStartFailures";
    private const string WatchdogChannelId = "screen_painter_watchdog";
    private const int WatchdogNotificationId = 4711;

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null) return;

        // Run the collection check + service start off the main thread; the
        // synchronous file I/O in GetAllCollectionsAsync could otherwise trip the
        // BroadcastReceiver's ANR limit on slow storage.
        var pendingResult = GoAsync();
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                bool hasEnabledCollections = await CheckForEnabledCollectionsAsync();
                if (!hasEnabledCollections)
                    return;

                if (TryStartForegroundService(context))
                {
                    ResetFailureCount();
                    Schedule(context, DefaultAlarmIntervalMs);
                    return;
                }

                int failures = RecordStartFailure();
                if (failures >= MaxConsecutiveStartFailures)
                {
                    GetLogger().LogError(
                        "Background watchdog stopped after {Count} consecutive start failures — asking the user to open the app",
                        failures);
                    NotifyWatchdogPaused(context);
                    return;
                }

                // Back off rather than hammering a restriction that will not lift within five
                // minutes; the delay doubles per failure, up to an hour.
                long delay = RetryDelayFor(failures);
                GetLogger().LogInformation(
                    "Background watchdog will retry in {Minutes} min (failure {Failure} of {Max})",
                    delay / 60000, failures, MaxConsecutiveStartFailures);
                Schedule(context, delay);
            }
            catch (Exception ex)
            {
                GetLogger().LogError(ex, "AlarmReceiver error");
            }
            finally
            {
                pendingResult?.Finish();
            }
        });
    }

    private static long RetryDelayFor(int failures)
    {
        int shift = Math.Min(Math.Max(failures - 1, 0), 8);
        return Math.Min(RetryAlarmIntervalMs * (1L << shift), MaxRetryAlarmIntervalMs);
    }

    /// <summary>
    /// Starts the foreground service, treating a background-start refusal as an ordinary "not
    /// now" instead of an unexplained crash in the log.
    /// </summary>
    private static bool TryStartForegroundService(Context context)
    {
        var serviceIntent = new Intent(context, typeof(WallpaperForegroundService));
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26))
                context.StartForegroundService(serviceIntent);
            else
                context.StartService(serviceIntent);

            return true;
        }
        catch (Exception ex) when (IsBackgroundStartDenied(ex))
        {
            GetLogger().LogWarning(ex, "Watchdog cannot start the foreground service — background start not allowed");
            return false;
        }
        catch (Exception ex)
        {
            GetLogger().LogError(ex, "Watchdog could not start the foreground service");
            return false;
        }
    }

    private static bool IsBackgroundStartDenied(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
#pragma warning disable CA1416 // the type only exists on API 31+, but the type name is checked on every level
            if (current is ForegroundServiceStartNotAllowedException)
                return true;
#pragma warning restore CA1416

            if (current.GetType().Name.Contains("ForegroundServiceStartNotAllowed", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static int GetFailureCount()
    {
        try
        {
            return Microsoft.Maui.Storage.Preferences.Default.Get(FailureCountKey, 0);
        }
        catch (Exception ex)
        {
            // Best effort: an unreadable preference only means the counter restarts at zero.
            GetLogger().LogDebug(ex, "Could not read the watchdog failure counter");
            return 0;
        }
    }

    private static int RecordStartFailure()
    {
        int next = GetFailureCount() + 1;
        try
        {
            Microsoft.Maui.Storage.Preferences.Default.Set(FailureCountKey, next);
        }
        catch (Exception ex)
        {
            // Storage unavailable: the in-memory count for this run still bounds the loop.
            GetLogger().LogDebug(ex, "Could not persist the watchdog failure counter");
        }

        return next;
    }

    private static void ResetFailureCount()
    {
        try
        {
            if (GetFailureCount() != 0)
                Microsoft.Maui.Storage.Preferences.Default.Remove(FailureCountKey);
        }
        catch (Exception ex)
        {
            GetLogger().LogDebug(ex, "Could not reset the watchdog failure counter");
        }
    }

    /// <summary>
    /// Tells the user the watchdog gave up, because only they can lift the restriction (by opening
    /// the app). Deferred silently when notifications are not permitted.
    /// </summary>
    private static void NotifyWatchdogPaused(Context context)
    {
        try
        {
            var manager = (NotificationManager?)context.GetSystemService(Context.NotificationService);
            if (manager == null)
                return;

            if (OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                var channel = new NotificationChannel(
                    WatchdogChannelId,
                    "Background rotation watchdog",
                    NotificationImportance.Default);
                manager.CreateNotificationChannel(channel);
            }

            var flags = PendingIntentFlags.UpdateCurrent;
            if (OperatingSystem.IsAndroidVersionAtLeast(23))
                flags |= PendingIntentFlags.Immutable;

            var launchIntent = new Intent(context, typeof(MainActivity));
            var pending = PendingIntent.GetActivity(context, 0, launchIntent, flags);

            var builder = new NotificationCompat.Builder(context, WatchdogChannelId);
            builder.SetContentTitle("Background rotation paused");
            builder.SetContentText("Android will not let Screen Painter restart in the background. Open the app to resume.");
            builder.SetSmallIcon(Resource.Mipmap.appicon);
            builder.SetPriority(NotificationCompat.PriorityDefault);
            builder.SetAutoCancel(true);
            if (pending != null)
                builder.SetContentIntent(pending);

            manager.Notify(WatchdogNotificationId, builder.Build());
        }
        catch (Exception ex)
        {
            GetLogger().LogWarning(ex, "Could not post the watchdog notification");
        }
    }

    private static async System.Threading.Tasks.Task<bool> CheckForEnabledCollectionsAsync()
    {
        try
        {
            var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();
            if (scheduler == null) return true; // fail-safe: can't check, assume yes

            var collections = await scheduler.GetAllCollectionsAsync();
            return collections.Any(c => c.IsEnabled);
        }
        catch (Exception ex)
        {
            // Fail-safe: error checking, assume yes — but leave a trace of why.
            GetLogger().LogWarning(ex, "Could not check for enabled collections — assuming enabled");
            return true;
        }
    }

    public static void Schedule(Context context) => Schedule(context, DefaultAlarmIntervalMs);

    public static void Schedule(Context context, long intervalMs)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager == null) return;

        var intent = new Intent(context, typeof(AlarmReceiver));

        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(23))
        {
            flags |= PendingIntentFlags.Immutable;
        }
        var pending = PendingIntent.GetBroadcast(context, 0, intent, flags);
        if (pending == null) return;

        long triggerTime = SystemClock.ElapsedRealtime() + intervalMs;

        try
        {
            bool canExact = !OperatingSystem.IsAndroidVersionAtLeast(31) || alarmManager.CanScheduleExactAlarms();

            if (canExact && OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                // Exact + allow-while-idle grants a temporary exemption to start a
                // foreground service from the background on Android 12+.
                alarmManager.SetExactAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup, triggerTime, pending);
            }
            else
            {
                // Exact alarms not permitted by the user — fall back to a Doze-tolerant
                // inexact alarm so the watchdog still fires (best effort).
                if (OperatingSystem.IsAndroidVersionAtLeast(23))
                    alarmManager.SetAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup, triggerTime, pending);
                else
                    alarmManager.Set(AlarmType.ElapsedRealtimeWakeup, triggerTime, pending);
            }
        }
        catch (Exception ex)
        {
            GetLogger().LogWarning(ex, "AlarmReceiver failed to schedule watchdog alarm");
        }
    }

    public static void Cancel(Context context)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager == null) return;

        var intent = new Intent(context, typeof(AlarmReceiver));

        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(23))
        {
            flags |= PendingIntentFlags.Immutable;
        }
        var pending = PendingIntent.GetBroadcast(context, 0, intent, flags);
        if (pending != null)
        {
            alarmManager.Cancel(pending);
        }
    }

    private static ILogger GetLogger()
    {
        var factory = ServiceAccessor.GetService<ILoggerFactory>();
        return factory != null ? factory.CreateLogger("ScreenPainter.Platform") : NullLogger.Instance;
    }
}
#endif
