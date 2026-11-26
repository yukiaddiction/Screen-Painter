#if ANDROID
using Android.App;
using Android.Content;
using Android.OS;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Screen_Painter.Services.Scheduling;
using System.Linq;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Restarts rotation after reboot or app update. It must be exported, so any app can send to it; only
/// documented system actions are honoured (vendor QUICKBOOT_POWERON was dropped as spoofable).
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = true, DirectBootAware = true)]
[IntentFilter(new[]
{
    Intent.ActionBootCompleted,
    BootReceiver.LockedBootCompletedAction,
    BootReceiver.MyPackageReplacedAction
})]
public class BootReceiver : BroadcastReceiver
{
    public const string LockedBootCompletedAction = "android.intent.action.LOCKED_BOOT_COMPLETED";

    public const string MyPackageReplacedAction = "android.intent.action.MY_PACKAGE_REPLACED";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent == null) return;

        if (!IsHandledAction(intent.Action))
        {
            AndroidLog.For<BootReceiver>().LogDebug("BootReceiver ignored action {Action}", intent.Action);
            return;
        }

        var pendingResult = GoAsync();
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            var log = AndroidLog.For<BootReceiver>();
            try
            {
                log.LogInformation("Boot completed ({Action}) — checking for enabled collections", intent.Action);

                var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();
                bool startService = false;

                if (scheduler != null)
                {
                    try
                    {
                        // Before first unlock, credential-encrypted storage is unreadable here, so
                        // fall through to arming the watchdog alarm instead of giving up silently.
                        var collections = await scheduler.GetAllCollectionsAsync();
                        startService = collections.Any(c => c.IsEnabled);
                        if (!startService)
                            log.LogInformation("Boot — no enabled collections, skipping service start");
                    }
                    catch (System.Exception ex)
                    {
                        log.LogWarning(ex, "Boot — storage not yet accessible (pre-unlock); arming watchdog instead");
                        startService = false;
                    }
                }

                if (startService)
                {
                    log.LogInformation("Starting foreground service after boot");
                    try
                    {
                        ServiceStarter.Start(context);
                    }
                    catch (System.Exception startEx)
                    {
                        log.LogWarning(startEx, "BootReceiver could not start foreground service (background start restriction)");
                        AlarmReceiver.Schedule(context);
                    }
                }
                else
                {
                    // Keeps the watchdog chain alive across pre-unlock boots.
                    AlarmReceiver.Schedule(context);
                }
            }
            catch (System.Exception ex)
            {
                log.LogError(ex, "BootReceiver error");
            }
            finally
            {
                pendingResult?.Finish();
            }
        });
    }

    private static bool IsHandledAction(string? action)
        => action == Intent.ActionBootCompleted
           || action == LockedBootCompletedAction
           || action == MyPackageReplacedAction;
}
#endif
