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

/// <summary>
/// Watchdog alarm that restarts the foreground service if it died. Failed starts back off and give up
/// after <see cref="MaxConsecutiveStartFailures"/>, so a device that forbids background starts isn't
/// woken forever just to fail.
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
public class AlarmReceiver : BroadcastReceiver
{
    public const string ActionTimerTick = "com.yukiaddiction.screenpainter.ACTION_TIMER_TICK";

    private const int WatchdogRequestCode = 0;
    private const int TimerWakeupRequestCode = 1;

    private const long DefaultAlarmIntervalMs = 15 * 60 * 1000;
    private const long RetryAlarmIntervalMs = 5 * 60 * 1000;
    private const long MaxRetryAlarmIntervalMs = 60 * 60 * 1000;

    public const int MaxConsecutiveStartFailures = 5;

    private const string FailureCountKey = "AlarmReceiver.ConsecutiveStartFailures";
    private const string WatchdogChannelId = "screen_painter_watchdog";
    private const int WatchdogNotificationId = 4711;

    /// <summary>
    /// Runs off the main thread via GoAsync: the collection read does synchronous file I/O that could
    /// trip the receiver's ANR limit on slow storage.
    /// </summary>
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null) return;

        bool isTimerTick = string.Equals(intent?.Action, ActionTimerTick, StringComparison.Ordinal);

        if (isTimerTick && WallpaperForegroundService.NotifyTimerAlarmTick())
        {
            // Live service acquired its own partial WakeLock and queued an immediate timer evaluation.
            return;
        }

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
                    if (!isTimerTick)
                        Schedule(context, DefaultAlarmIntervalMs);
                    return;
                }

                if (isTimerTick)
                    return;

                int failures = RecordStartFailure();
                if (failures >= MaxConsecutiveStartFailures)
                {
                    AndroidLog.For<AlarmReceiver>().LogError(
                        "Background watchdog stopped after {Count} consecutive start failures — asking the user to open the app",
                        failures);
                    NotifyWatchdogPaused(context);
                    return;
                }

                long delay = RetryDelayFor(failures);
                AndroidLog.For<AlarmReceiver>().LogInformation(
                    "Background watchdog will retry in {Minutes} min (failure {Failure} of {Max})",
                    delay / 60000, failures, MaxConsecutiveStartFailures);
                Schedule(context, delay);
            }
            catch (Exception ex)
            {
                AndroidLog.For<AlarmReceiver>().LogError(ex, "AlarmReceiver error");
            }
            finally
            {
                pendingResult?.Finish();
            }
        });
    }

    private static long RetryDelayFor(int failures)
    {
        // Exponential back-off: 5 min * 2^(failures-1), shift clamped to 0..8 to avoid overflow, capped at 1 hour.
        int shift = Math.Min(Math.Max(failures - 1, 0), 8);
        return Math.Min(RetryAlarmIntervalMs * (1L << shift), MaxRetryAlarmIntervalMs);
    }

    /// <summary>Logs a background-start refusal as an expected "not now" rather than an error.</summary>
    private static bool TryStartForegroundService(Context context)
    {
        try
        {
            ServiceStarter.Start(context);
            return true;
        }
        catch (Exception ex) when (IsBackgroundStartDenied(ex))
        {
            AndroidLog.For<AlarmReceiver>().LogWarning(ex, "Watchdog cannot start the foreground service — background start not allowed");
            return false;
        }
        catch (Exception ex)
        {
            AndroidLog.For<AlarmReceiver>().LogError(ex, "Watchdog could not start the foreground service");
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
            AndroidLog.For<AlarmReceiver>().LogDebug(ex, "Could not read the watchdog failure counter");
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
            AndroidLog.For<AlarmReceiver>().LogDebug(ex, "Could not persist the watchdog failure counter");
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
            AndroidLog.For<AlarmReceiver>().LogDebug(ex, "Could not reset the watchdog failure counter");
        }
    }

    /// <summary>Only the user can lift the restriction (by opening the app), so they must be told the watchdog gave up.</summary>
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
            AndroidLog.For<AlarmReceiver>().LogWarning(ex, "Could not post the watchdog notification");
        }
    }

    /// <summary>Fails safe: if collections can't be checked, assume one is enabled so the watchdog keeps running.</summary>
    private static async System.Threading.Tasks.Task<bool> CheckForEnabledCollectionsAsync()
    {
        try
        {
            var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();
            if (scheduler == null) return true;

            var collections = await scheduler.GetAllCollectionsAsync();
            return collections.Any(c => c.IsEnabled);
        }
        catch (Exception ex)
        {
            AndroidLog.For<AlarmReceiver>().LogWarning(ex, "Could not check for enabled collections — assuming enabled");
            return true;
        }
    }

    public static void Schedule(Context context) => Schedule(context, DefaultAlarmIntervalMs);

    public static void Schedule(Context context, long intervalMs)
    {
        ScheduleAlarmInternal(context, BuildAlarmIntent(context, WatchdogRequestCode, action: null), intervalMs, "watchdog");
    }

    /// <summary>
    /// Arms a Doze-tolerant alarm for the earliest due timer collection so timers stay accurate even
    /// while the device CPU sleeps and Task.Delay pauses.
    /// </summary>
    public static void ScheduleTimerWakeup(Context context, DateTime nextDueUtc)
    {
        long delayMs = Math.Max(1000L, (long)Math.Ceiling((nextDueUtc - DateTime.UtcNow).TotalMilliseconds));
        ScheduleAlarmInternal(context, BuildAlarmIntent(context, TimerWakeupRequestCode, ActionTimerTick), delayMs, "timer wakeup");
    }

    public static void CancelTimerWakeup(Context context)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager == null) return;

        var pending = BuildAlarmIntent(context, TimerWakeupRequestCode, ActionTimerTick);
        if (pending != null)
            alarmManager.Cancel(pending);
    }

    public static void Cancel(Context context)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager == null) return;

        var pending = BuildAlarmIntent(context, WatchdogRequestCode, action: null);
        if (pending != null)
        {
            alarmManager.Cancel(pending);
        }

        CancelTimerWakeup(context);
    }

    private static void ScheduleAlarmInternal(Context context, PendingIntent? pending, long intervalMs, string label)
    {
        var alarmManager = (AlarmManager?)context.GetSystemService(Context.AlarmService);
        if (alarmManager == null || pending == null) return;

        long triggerTime = SystemClock.ElapsedRealtime() + intervalMs;

        try
        {
            bool canExact = !OperatingSystem.IsAndroidVersionAtLeast(31) || alarmManager.CanScheduleExactAlarms();

            if (canExact && OperatingSystem.IsAndroidVersionAtLeast(23))
            {
                // Exact + allow-while-idle wakes the CPU accurately and grants the temporary FGS
                // start exemption on Android 12+.
                alarmManager.SetExactAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup, triggerTime, pending);
            }
            else
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(23))
                    alarmManager.SetAndAllowWhileIdle(AlarmType.ElapsedRealtimeWakeup, triggerTime, pending);
                else
                    alarmManager.Set(AlarmType.ElapsedRealtimeWakeup, triggerTime, pending);
            }
        }
        catch (Exception ex)
        {
            AndroidLog.For<AlarmReceiver>().LogWarning(ex, "AlarmReceiver failed to schedule {Label} alarm", label);
        }
    }

    /// <summary>Shared by Schedule and Cancel: any mismatch in request code, intent or flags would make Cancel miss the armed alarm.</summary>
    private static PendingIntent? BuildAlarmIntent(Context context, int requestCode, string? action)
    {
        var intent = new Intent(context, typeof(AlarmReceiver));
        if (!string.IsNullOrEmpty(action))
            intent.SetAction(action);

        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(23))
        {
            flags |= PendingIntentFlags.Immutable;
        }

        return PendingIntent.GetBroadcast(context, requestCode, intent, flags);
    }
}
#endif
