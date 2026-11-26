#if ANDROID
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Screen_Painter.Services;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using AndroidX.Core.App;
using Microsoft.Extensions.Logging;
using Screen_Painter.Models;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Logging;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Storage;
using Screen_Painter.Services.Wallpaper;

namespace Screen_Painter.Platforms.Android;

[Service(Name = "com.yukiaddiction.screenpainter.WallpaperForegroundService", ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public class WallpaperForegroundService : Service
{
    private const int NotificationId = 1001;
    private const string ChannelId = "screen_painter_service_channel";
    private const double MinimumRotationCooldownSeconds = 2.0;
    private ScreenAwakeReceiver? _awakeReceiver;
    private HomeKeyReceiver? _homeKeyReceiver;
    private CancellationTokenSource? _timerCts;
    // Guards _timerCts so the start path and the timeout path cannot interleave.
    private readonly object _timerCtsLock = new();
    private int _evaluationInProgress;
    private int _evaluationSkipCount;
    private DateTime _lastEvaluationSkipLog = DateTime.MinValue;
    private DateTime _lastNoActiveCollectionsLog = DateTime.MinValue;
    private DateTime _lastIntervalWaitingLog = DateTime.MinValue;
    private volatile bool _onHomeScreen;
    // Whether the screen is on and unlocked. ScreenAwakeReceiver reports only ScreenOff and
    // UserPresent (screen on + unlocked), which is exactly the state the OnVisible poll needs.
    private volatile bool _screenOn = true;
    private HashSet<string>? _launcherPackages;
    private int _onVisibleCheckInProgress;

    /// <summary>
    /// Pending screen-off/on notifications, capacity one. A newer event replaces an older one that
    /// has not been processed yet, so the single reader always wakes up to the current screen state.
    /// </summary>
    private readonly Channel<bool> _screenEvents = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly object _screenEventPumpLock = new();
    private Task? _screenEventPump;
    private volatile bool _lastKnownActive = true;
    private static WallpaperForegroundService? _instance;
    // Persisted, so a restarted service resumes each collection's cadence instead of treating it
    // as "never rotated" and rotating again immediately.
    public static readonly Screen_Painter.Services.Scheduling.RotationGate Gate =
        new(new PreferencesRotationStore());

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        _instance = this;
        CreateNotificationChannel();
        RegisterAwakeReceiver();
        RegisterHomeKeyReceiver();
    }

    [Register("onStartCommand", "(Landroid/content/Intent;II)I", "GetOnStartCommand_Landroid_content_Intent_IIHandler")]
    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        try
        {
            var notification = BuildNotification();

            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            }
            else
            {
                StartForeground(NotificationId, notification);
            }
        }
        catch (Exception ex)
        {
            // StartForeground can throw (e.g. ForegroundServiceStartNotAllowedException on
            // Android 12+). Stop cleanly and let the watchdog alarm retry later instead of
            // crashing the whole process.
            AndroidLog.For<WallpaperForegroundService>().LogError(ex, "StartForeground failed — stopping service, watchdog will retry");
            try { AlarmReceiver.Schedule(this); } catch { }
            StopSelf();

            // Nothing is left to restart: the watchdog alarm is already scheduled, so asking Android
            // to recreate this service only produced a second, duplicate start.
            return StartCommandResult.NotSticky;
        }

        // Android dispatches service callbacks on the main thread, so OnStartCommand cannot run
        // concurrently and no duplicate-start guard is needed here.
        if (_timerCts != null && !_timerCts.IsCancellationRequested)
        {
            AndroidLog.For<WallpaperForegroundService>().LogDebug("Foreground service already running — skipping reinit");
            AlarmReceiver.Schedule(this);
            return StartCommandResult.Sticky;
        }

        AndroidLog.For<WallpaperForegroundService>().LogInformation("Foreground service started");

        CancellationToken loopToken;
        lock (_timerCtsLock)
        {
            _timerCts?.Cancel();
            _timerCts?.Dispose();
            _timerCts = new CancellationTokenSource();
            loopToken = _timerCts.Token;
        }

        // The loop's first collection read and every trigger evaluation happen here; running
        // it from a thread-pool thread keeps that work off the main thread that delivered this
        // OnStartCommand (startService / boot / alarm).
        _ = Task.Run(() => RunBackgroundTimerLoopAsync(loopToken));

        AlarmReceiver.Schedule(this);

        return StartCommandResult.Sticky;
    }

    /// <summary>
    /// Called by the system when a time-limited foreground service type reaches its limit
    /// (Android 14+). specialUse is not time-limited, but handle it defensively: stop
    /// cleanly and schedule the watchdog alarm to restart, instead of the system throwing
    /// ForegroundServiceDidNotStopInTimeException and crashing the app.
    /// </summary>
    public override void OnTimeout(int startId)
    {
        HandleServiceTimeout(startId);
        base.OnTimeout(startId);
    }

    private void HandleServiceTimeout(int startId)
    {
        try
        {
            AndroidLog.For<WallpaperForegroundService>().LogWarning("Foreground service timeout reached (startId: {StartId}) — stopping and scheduling restart", startId);
            AlarmReceiver.Schedule(this);
            // Stop the polling loop as well: StopSelf alone leaves it running, so the
            // watchdog restart would then produce two concurrent loops. Cancelled, not
            // disposed, because the loop still holds the token.
            lock (_timerCtsLock)
            {
                _timerCts?.Cancel();
            }
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
        }
        catch (Exception ex)
        {
            AndroidLog.For<WallpaperForegroundService>().LogError(ex, "Error handling service timeout");
        }
    }

    /// <summary>
    /// Called when the user swipes the app away from recents. The service may be killed
    /// shortly after — schedule the watchdog alarm so it restarts.
    /// </summary>
    public override void OnTaskRemoved(Intent? rootIntent)
    {
        try
        {
            AndroidLog.For<WallpaperForegroundService>().LogInformation("Task removed — scheduling watchdog restart");
            AlarmReceiver.Schedule(this);
        }
        catch
        {
        }
        base.OnTaskRemoved(rootIntent);
    }

    private async Task RunBackgroundTimerLoopAsync(CancellationToken token)
    {
        int tickCount = 0;
        long elapsedSeconds = 0;

        while (!token.IsCancellationRequested)
        {
            // One snapshot of the collection list drives the whole cycle. The polling plan, the
            // timer evaluation and the OnVisible evaluation each used to read it again from storage.
            var collections = await GetCollectionsSnapshotAsync();
            if (collections == null)
            {
                // The scheduler is unavailable or the read failed. Retry at the default cadence:
                // stopping would leave a service the watchdog alarm cannot restart.
                if (!await WaitForNextCycleAsync(GetCycleCadence().TimerSeconds, token))
                    break;

                continue;
            }

            // Determine what the service actually needs to do this cycle. When no
            // collection is enabled, stop the service and let the watchdog alarm
            // re-check later instead of polling every few seconds 24/7.
            var plan = PlanPolling(collections);
            if (!plan.HasEnabled)
            {
                AndroidLog.For<WallpaperForegroundService>().LogInformation("No enabled collections — stopping foreground service; watchdog will restart when enabled");
                StopSelf();
                return;
            }

            int delaySeconds = GetCycleDelaySeconds(plan);

            try
            {
                await EvaluateTimerRotationsAsync(collections);
            }
            catch (Exception ex)
            {
                AndroidLog.For<WallpaperForegroundService>().LogError(ex, "Timer loop error");
            }

            // OnVisible detects the home-screen ↔ app transition in UsageStats. It is only
            // meaningful while the screen is on and unlocked (the evaluation itself checks the
            // keyguard), and it is pointless when no collection uses the trigger, so both cases
            // skip the scan entirely instead of running it twice per cycle.
            if (plan.HasOnVisible && _screenOn)
            {
                try
                {
                    await EvaluateOnVisibleHomeTriggerAsync(collections);
                }
                catch (Exception ex)
                {
                    AndroidLog.For<WallpaperForegroundService>().LogError(ex, "OnVisible home trigger error");
                }
            }

            if (!await WaitForNextCycleAsync(delaySeconds, token))
                break;

            tickCount++;
            elapsedSeconds += delaySeconds;
            if (tickCount % 60 == 0)
            {
                AndroidLog.For<WallpaperForegroundService>().LogInformation("Polling heartbeat — {Minutes} minutes elapsed, {Rotations} total rotations",
                    elapsedSeconds / 60,
                    Gate.Count);
            }
        }
    }

    /// <summary>
    /// The collection list the whole cycle works from. <c>null</c> means the scheduler could not
    /// provide one (service not resolved, or the read failed) and the cycle should be retried.
    /// </summary>
    private static async Task<List<WallpaperCollection>?> GetCollectionsSnapshotAsync()
    {
        var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();
        if (scheduler == null)
            return null;

        try
        {
            return await scheduler.GetAllCollectionsAsync();
        }
        catch
        {
            return null;
        }
    }

    private PollingPlan PlanPolling(List<WallpaperCollection> collections)
    {
        var hasEnabled = collections.Any(c => c.IsEnabled);

        // Bound the rotation-gate dictionary to collections that still exist.
        Gate.PruneToValidIds(collections.Select(c => c.Id));

        _lastKnownActive = hasEnabled;
        return new PollingPlan(
            HasEnabled: hasEnabled,
            HasTimer: collections.Any(c => c.IsEnabled && c.IsTimerEnabled),
            HasOnVisible: collections.Any(c => c.IsEnabled && c.OnVisibleMode != OnVisibleMode.None));
    }

    private sealed record PollingPlan(bool HasEnabled, bool HasTimer, bool HasOnVisible);

    /// <summary>Shipped cadences, used when the settings object is unavailable or a value is invalid.</summary>
    private static readonly ForegroundServiceSettings FallbackForegroundServiceSettings = new();

    /// <summary>
    /// The three loop cadences from the ForegroundService settings. A missing or non-positive
    /// configured value falls back to its shipped default, so a bad appsettings entry cannot turn
    /// the loop into a busy spin.
    /// </summary>
    private static (int TimerSeconds, int OnVisibleSeconds, int IdleSeconds) GetCycleCadence()
    {
        var settings = ServiceAccessor.GetService<AppSettings>()?.ForegroundService ?? FallbackForegroundServiceSettings;
        var fallback = FallbackForegroundServiceSettings;

        return (
            settings.PollingIntervalSeconds > 0 ? settings.PollingIntervalSeconds : fallback.PollingIntervalSeconds,
            settings.OnVisiblePollingIntervalSeconds > 0 ? settings.OnVisiblePollingIntervalSeconds : fallback.OnVisiblePollingIntervalSeconds,
            settings.IdlePollingIntervalSeconds > 0 ? settings.IdlePollingIntervalSeconds : fallback.IdlePollingIntervalSeconds);
    }

    /// <summary>
    /// How long the next cycle waits. When more than one trigger needs checking, the shorter
    /// configured cadence drives the cycle: both checks share the snapshot the cycle already has,
    /// so the second one costs nothing extra.
    /// </summary>
    private static int GetCycleDelaySeconds(PollingPlan plan)
    {
        var cadence = GetCycleCadence();

        if (plan.HasTimer && plan.HasOnVisible)
            return Math.Min(cadence.TimerSeconds, cadence.OnVisibleSeconds);
        if (plan.HasTimer)
            return cadence.TimerSeconds;
        if (plan.HasOnVisible)
            return cadence.OnVisibleSeconds;

        return cadence.IdleSeconds;
    }

    /// <summary>Waits for the next cycle. Returns false when the loop was cancelled.</summary>
    private static async Task<bool> WaitForNextCycleAsync(int delaySeconds, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, delaySeconds)), token);
            return true;
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }

    private async Task EvaluateTimerRotationsAsync(List<WallpaperCollection> collections)
    {
        if (Interlocked.Exchange(ref _evaluationInProgress, 1) == 1)
        {
            var skipped = Interlocked.Increment(ref _evaluationSkipCount);
            var now = DateTime.UtcNow;
            if ((now - _lastEvaluationSkipLog).TotalMinutes >= 5)
            {
                AndroidLog.For<WallpaperForegroundService>().LogWarning("Timer eval — previous evaluation still in progress ({Skips} skips over {Minutes:F0} min)",
                    skipped, (now - _lastEvaluationSkipLog).TotalMinutes);
                Interlocked.Exchange(ref _evaluationSkipCount, 0);
                _lastEvaluationSkipLog = now;
            }
            return;
        }

        var log = AndroidLog.For<WallpaperForegroundService>();
        try
        {
            var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
            if (rotationService == null)
            {
                log.LogWarning("Timer eval skipped — services not available");
                return;
            }

            bool isKeyguardLocked = IsKeyguardLocked();

            var activeTimerCollections = collections.Where(c => c.IsEnabled && c.IsTimerEnabled).ToList();

            if (!activeTimerCollections.Any())
            {
                var now = DateTime.UtcNow;
                if ((now - _lastNoActiveCollectionsLog).TotalMinutes >= 5)
                {
                    log.LogWarning("Timer eval — no active timer collections (total collections: {Total}, enabled: {Enabled}, timer: {Timer})",
                        collections.Count, collections.Count(c => c.IsEnabled), collections.Count(c => c.IsTimerEnabled));
                    _lastNoActiveCollectionsLog = now;
                }
                return;
            }

            int deferred = 0;
            if (isKeyguardLocked)
            {
                foreach (var collection in activeTimerCollections.Where(c =>
                             Gate.ShouldRotateTimerCollection(c, DateTime.UtcNow) &&
                             (c.Target == TargetScreen.Both || c.Target == TargetScreen.Home)))
                {
                    log.LogDebug("Rotation deferred (keyguard locked) — collection: {Name}, target: {Target}",
                        collection.Name, collection.Target);
                    deferred++;
                }
            }

            // Atomically claim the rotation window; a simultaneous screen-wake event competing for
            // the same collection will lose the CAS and skip. The keyguard-deferred collections were
            // already counted above, so they are excluded from this pass.
            var (rotated, cooldownSkip) = await RotateMatchingAsync(
                activeTimerCollections,
                rotationService,
                log,
                collection => Gate.ShouldRotateTimerCollection(collection, DateTime.UtcNow) &&
                              (!isKeyguardLocked ||
                               (collection.Target != TargetScreen.Both && collection.Target != TargetScreen.Home)),
                MinimumRotationCooldownSeconds,
                () => DateTime.UtcNow,
                collection => log.LogInformation("Timer trigger: applying wallpaper — collection: {Name}, target: {Target}",
                    collection.Name, collection.Target));

            if (rotated > 0 || deferred > 0 || cooldownSkip > 0)
            {
                log.LogInformation("Timer check result — rotated: {Rotated}, keyguard-deferred: {Deferred}, cooldown-skipped: {Cooldown}, total active: {Total}",
                    rotated, deferred, cooldownSkip, activeTimerCollections.Count);
            }
            else
            {
                var now = DateTime.UtcNow;
                if ((now - _lastIntervalWaitingLog).TotalMinutes >= 5)
                {
                    log.LogInformation("Timer eval — {Count} active timer collection(s) waiting for interval to elapse",
                        activeTimerCollections.Count);
                    _lastIntervalWaitingLog = now;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _evaluationInProgress, 0);
        }
    }

    private bool IsKeyguardLocked()
    {
        try
        {
            var keyguardManager = (KeyguardManager?)GetSystemService(KeyguardService);
            return keyguardManager?.IsKeyguardLocked ?? false;
        }
        catch
        {
            return false;
        }
    }

    private bool HasUsageStatsPermission()
    {
        try
        {
            var appOps = (AppOpsManager?)GetSystemService(AppOpsService);
            if (appOps == null) return false;
            var mode = appOps.CheckOpNoThrow(AppOpsManager.OpstrGetUsageStats, Process.MyUid(), PackageName ?? string.Empty);
            return mode == AppOpsManagerMode.Allowed;
        }
        catch
        {
            return false;
        }
    }

    private HashSet<string> GetLauncherPackages()
    {
        if (_launcherPackages != null)
            return _launcherPackages;

        var packages = new HashSet<string>();
        try
        {
            var intent = new Intent(Intent.ActionMain);
            intent.AddCategory(Intent.CategoryHome);
            var resolveInfoList = PackageManager.QueryIntentActivities(intent, PackageInfoFlags.MatchDefaultOnly);
            foreach (var ri in resolveInfoList!)
            {
                if (!string.IsNullOrEmpty(ri.ActivityInfo?.PackageName))
                    packages.Add(ri.ActivityInfo.PackageName);
            }
        }
        catch { }
        _launcherPackages = packages;
        return packages;
    }

    /// <summary>
    /// The package that most recently came to the foreground inside <paramref name="window"/>.
    ///
    /// <para>
    /// Launchers are included unless <paramref name="excludeLaunchers"/> is set, because the
    /// caller has to be able to see that the launcher itself is what is on screen — that is the
    /// difference between "the user went home" and "an app is in front".
    /// </para>
    ///
    /// <para>
    /// This reads <c>UsageEvents</c> rather than <c>QueryUsageStats</c>. The latter's Daily
    /// interval ignores the requested range and reports whole-day buckets, so its answer was
    /// "some app you used today" no matter when the question was asked: pressing home from the
    /// launcher looked like leaving an app, and the Hide rotation fired every single time.
    /// </para>
    /// </summary>
    private string? GetLastForegroundPackage(TimeSpan window, bool excludeLaunchers)
    {
        var usageStatsManager = (UsageStatsManager?)GetSystemService(UsageStatsService);
        if (usageStatsManager == null)
            return null;

        var launcherPackages = GetLauncherPackages();
        var endTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var beginTime = endTime - (long)window.TotalMilliseconds;

        string? latest = null;
        long latestStamp = long.MinValue;

        try
        {
            var events = usageStatsManager.QueryEvents(beginTime, endTime);
            if (events == null)
                return null;

            var evt = new UsageEvents.Event();
            while (events.HasNextEvent)
            {
                events.GetNextEvent(evt);

                var package = evt.PackageName;
                if (string.IsNullOrEmpty(package))
                    continue;

                if (excludeLaunchers && launcherPackages.Contains(package))
                    continue;

                bool cameToFront;
#pragma warning disable CA1416, CA1422 // the deprecated constant is still the only signal every API level reports
                cameToFront = evt.EventType == UsageEventType.ActivityResumed ||
                              evt.EventType == UsageEventType.MoveToForeground;
#pragma warning restore CA1416, CA1422

                if (!cameToFront)
                    continue;

                // Ordered by time, but not guaranteed across resume/move pairs.
                if (evt.TimeStamp >= latestStamp)
                {
                    latestStamp = evt.TimeStamp;
                    latest = package;
                }
            }
        }
        catch (Exception ex)
        {
            AndroidLog.For<WallpaperForegroundService>().LogWarning(ex, "UsageEvents scan failed");
        }

        return latest;
    }

    private async Task EvaluateOnVisibleHomeTriggerAsync(List<WallpaperCollection> collections)
    {
        if (Interlocked.Exchange(ref _onVisibleCheckInProgress, 1) == 1)
            return;

        var log = AndroidLog.For<WallpaperForegroundService>();
        try
        {
            if (IsKeyguardLocked())
                return;

            bool hasReveal = collections.Any(c => c.IsEnabled && c.OnVisibleMode == OnVisibleMode.Reveal);
            bool hasHide = collections.Any(c => c.IsEnabled && c.OnVisibleMode == OnVisibleMode.Hide);

            if (!hasReveal && !hasHide)
                return;

            if (!HasUsageStatsPermission())
            {
                log.LogWarning("OnVisible: PACKAGE_USAGE_STATS not granted — grant Usage Access in Settings");
                return;
            }

            var launcherPackages = GetLauncherPackages();
            if (!launcherPackages.Any()) return;

            // One shared event scan (see GetLastForegroundPackage); the previous two
            // QueryUsageStats probes used whole-day buckets and ignored the range they were given.
            var lastForegroundPackage = GetLastForegroundPackage(TimeSpan.FromMinutes(10), excludeLaunchers: false);

            if (string.IsNullOrEmpty(lastForegroundPackage))
            {
                log.LogInformation("OnVisible detect: could not determine foreground app");
                return;
            }

            log.LogInformation("OnVisible detect: last package={Package}, launcherPackages={Launchers}",
                lastForegroundPackage, string.Join(",", launcherPackages));

            bool isLauncher = launcherPackages.Contains(lastForegroundPackage);

            if (isLauncher && !_onHomeScreen)
            {
                _onHomeScreen = true;
                if (hasReveal)
                {
                    log.LogInformation("OnVisible Reveal: home detected — pkg={Package}", lastForegroundPackage);
                    var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
                    if (rotationService != null)
                        await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Reveal);
                }
            }
            else if (!isLauncher && _onHomeScreen)
            {
                _onHomeScreen = false;
                if (hasHide)
                {
                    log.LogInformation("OnVisible Hide: app launched — pkg={Package}", lastForegroundPackage);
                    var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
                    if (rotationService != null)
                        await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Hide);
                }
            }
            else
            {
                _onHomeScreen = isLauncher;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _onVisibleCheckInProgress, 0);
        }
    }

    /// <summary>
    /// Applies a claimed rotation and commits it only when it did not throw. A claim that produced
    /// no wallpaper is released, otherwise the collection counts as rotated and is frozen for a
    /// whole cooldown with nothing on screen to show for it.
    /// </summary>
    private static async Task RotateAndCommitAsync(
        IWallpaperRotationService rotationService,
        WallpaperCollection collection,
        TargetScreen target,
        ILogger log)
    {
        try
        {
            await rotationService.RotateCollectionWallpaperAsync(collection, target, fastApply: true);
            Gate.CommitRotation(collection.Id, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Gate.ReleaseClaim(collection.Id);
            log.LogWarning(ex, "Rotation failed for collection {Name} — claim released", collection.Name);
        }
    }

    /// <summary>
    /// Claims and rotates every collection matching <paramref name="filter"/>. The trigger-specific
    /// parts stay at the call site: the cooldown window, the clock (some triggers compare local
    /// time, the timer uses UTC) and the log lines.
    /// </summary>
    private static async Task<(int Rotated, int ClaimSkipped)> RotateMatchingAsync(
        IEnumerable<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log,
        Func<WallpaperCollection, bool> filter,
        double cooldownSeconds,
        Func<DateTime> now,
        Action<WallpaperCollection> onRotating,
        Action<WallpaperCollection>? onClaimSkipped = null)
    {
        int rotated = 0;
        int claimSkipped = 0;

        foreach (var collection in collections.Where(filter))
        {
            if (!Gate.TryBeginRotation(collection.Id, cooldownSeconds, now()))
            {
                claimSkipped++;
                onClaimSkipped?.Invoke(collection);
                continue;
            }

            onRotating(collection);
            await RotateAndCommitAsync(rotationService, collection, collection.Target, log);
            rotated++;
        }

        return (rotated, claimSkipped);
    }

    /// <summary>
    /// Entry point invoked by <see cref="ScreenAwakeReceiver"/>. Forwards the screen event to the
    /// long-lived service instance so the (potentially slow) wallpaper work runs outside the
    /// BroadcastReceiver's ~10s execution limit. Returns false if no live service is available.
    /// </summary>
    public static bool NotifyScreenEvent(bool isScreenOff)
    {
        var instance = _instance;
        if (instance == null)
            return false;

        instance.HandleScreenEvent(isScreenOff);
        return true;
    }

    /// <summary>
    /// Entry point invoked by <see cref="HomeKeyReceiver"/>. Forwards the home key event to the
    /// long-lived service instance so wallpaper work runs outside the BroadcastReceiver's ~10s
    /// execution limit. Returns false if no live service is available.
    /// </summary>
    public static bool NotifyHomeKeyEvent()
    {
        var instance = _instance;
        if (instance == null)
            return false;

        instance._onHomeScreen = true;
        instance.HandleHomeKeyEvent();
        return true;
    }

    private void HandleHomeKeyEvent()
    {
        var log = AndroidLog.For<WallpaperForegroundService>();
        var wakeLock = AcquireScreenEventWakeLock(log);

        _ = Task.Run(async () =>
        {
            try
            {
                var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
                var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();

                if (rotationService == null || scheduler == null)
                {
                    log.LogWarning("Home key event skipped — services not available");
                    return;
                }

                var collections = await scheduler.GetAllCollectionsAsync();
                await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Reveal);

                // Immediate Hide: user just left an app — check what was in front a moment ago.
                // Only a genuine app counts: with the launcher already in front there is nothing
                // to hide from, which is what made Hide fire on every home press.
                if (HasUsageStatsPermission())
                {
                    var lastNonLauncher = GetLastForegroundPackage(TimeSpan.FromSeconds(60), excludeLaunchers: true);

                    if (!string.IsNullOrEmpty(lastNonLauncher))
                    {
                        log.LogInformation("OnVisible Hide (instant via home key): last app={Package}", lastNonLauncher);
                        await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Hide);
                    }
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Home key event processing error");
            }
            finally
            {
                ReleaseWakeLock(wakeLock, log);
            }
        });
    }

    private static async Task ApplyOnVisibleWallpapersAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log,
        OnVisibleMode mode = OnVisibleMode.Reveal)
    {
        var active = collections.Where(c => c.IsEnabled && c.OnVisibleMode == mode).ToList();
        if (!active.Any())
        {
            log.LogDebug("OnVisible ({Mode}): no active collections", mode);
            return;
        }

        await RotateMatchingAsync(
            active,
            rotationService,
            log,
            _ => true,
            MinimumRotationCooldownSeconds,
            () => DateTime.Now,
            collection => log.LogInformation("OnVisible ({Mode}): applying wallpaper — collection: {Name}, target: {Target}", mode, collection.Name, collection.Target),
            collection => log.LogDebug("OnVisible ({Mode}) skipped — collection: {Name}", mode, collection.Name));
    }

    private void HandleScreenEvent(bool isScreenOff)
    {
        // The screen can switch off and on again while a rotation is still running. The old
        // drop-flag threw away every event that arrived during work, including the last one, so the
        // service could keep believing the opposite screen state. The queue keeps only the newest
        // pending state, which is the only one that still describes reality by the time it runs.
        _onHomeScreen = !isScreenOff;
        _screenOn = !isScreenOff;

        if (!_lastKnownActive)
        {
            AndroidLog.For<WallpaperForegroundService>().LogDebug("Screen event ignored — no enabled collections");
            return;
        }

        EnsureScreenEventPump(AndroidLog.For<WallpaperForegroundService>());
        _screenEvents.Writer.TryWrite(isScreenOff);
    }

    /// <summary>Starts the one reader that processes screen events in order.</summary>
    private void EnsureScreenEventPump(ILogger log)
    {
        lock (_screenEventPumpLock)
        {
            _screenEventPump ??= Task.Run(PumpScreenEventsAsync);
        }
    }

    private async Task PumpScreenEventsAsync()
    {
        var log = AndroidLog.For<WallpaperForegroundService>();
        try
        {
            await foreach (bool isScreenOff in _screenEvents.Reader.ReadAllAsync())
            {
                var wakeLock = AcquireScreenEventWakeLock(log);
                try
                {
                    await ProcessScreenEventAsync(isScreenOff, log);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Screen event processing error");
                }
                finally
                {
                    ReleaseWakeLock(wakeLock, log);
                }
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Screen event pump stopped");
        }
    }

    private PowerManager.WakeLock? AcquireScreenEventWakeLock(ILogger log)
    {
        try
        {
            var powerManager = (PowerManager?)GetSystemService(PowerService);
            var wakeLock = powerManager?.NewWakeLock(
                WakeLockFlags.Partial,
                $"ScreenPainter:ScreenEvent:{Guid.NewGuid()}");
            wakeLock?.Acquire(AppConstants.WakeLockTimeoutMs);
            log.LogDebug("Screen-event WakeLock acquired");
            return wakeLock;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Screen-event WakeLock acquire failed");
            return null;
        }
    }

    private static void ReleaseWakeLock(PowerManager.WakeLock? wakeLock, ILogger log)
    {
        try
        {
            if (wakeLock != null && wakeLock.IsHeld)
            {
                wakeLock.Release();
                log.LogDebug("Screen-event WakeLock released");
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Screen-event WakeLock release failed");
        }
    }

    private static async Task ProcessScreenEventAsync(bool isScreenOff, ILogger log)
    {
        var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
        var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();

        if (rotationService == null || scheduler == null)
        {
            log.LogWarning("Screen event skipped — services not available");
            return;
        }

        var collections = await scheduler.GetAllCollectionsAsync();

        if (isScreenOff)
        {
            await ApplyScreenAwakeWallpapersAsync(collections, rotationService, log);
            await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Hide);
        }
        else
        {
            await ApplyScreenAwakeFailSafeAsync(collections, rotationService, log);
            await ApplyDeferredTimerRotationsAsync(collections, rotationService, log);
            await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Reveal);
        }
    }

    private static async Task ApplyScreenAwakeWallpapersAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log)
    {
        var activeAwake = collections.Where(c => c.IsEnabled && c.IsScreenAwakeEnabled).ToList();
        if (!activeAwake.Any())
        {
            log.LogDebug("ScreenOff: no active ScreenAwake collections");
            return;
        }

        await RotateMatchingAsync(
            activeAwake,
            rotationService,
            log,
            _ => true,
            MinimumRotationCooldownSeconds,
            () => DateTime.Now,
            collection => log.LogInformation("ScreenAwake trigger: applying wallpaper — collection: {Name}, target: {Target}", collection.Name, collection.Target),
            collection => log.LogInformation("ScreenAwake skipped (rotation claimed by another trigger) — collection: {Name}", collection.Name));
    }

    private static async Task ApplyScreenAwakeFailSafeAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log)
    {
        var activeAwake = collections.Where(c => c.IsEnabled && c.IsScreenAwakeEnabled).ToList();

        // Only rotate if the last rotation is older than the recent-threshold window.
        // TryBeginRotation atomically claims the window so a concurrent timer tick
        // cannot also rotate the same collection.
        await RotateMatchingAsync(
            activeAwake,
            rotationService,
            log,
            _ => true,
            AppConstants.RecentRotationThresholdSeconds,
            () => DateTime.Now,
            collection => log.LogInformation("ScreenAwake fail-safe: applying wallpaper — collection: {Name}, target: {Target}", collection.Name, collection.Target),
            collection => log.LogDebug("ScreenAwake fail-safe: skipped (rotated recently) — collection: {Name}", collection.Name));
    }

    private static async Task ApplyDeferredTimerRotationsAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log)
    {
        var activeTimer = collections.Where(c => c.IsEnabled && c.IsTimerEnabled).ToList();
        await RotateMatchingAsync(
            activeTimer,
            rotationService,
            log,
            collection => Gate.ShouldRotateTimerCollection(collection, DateTime.Now),
            MinimumRotationCooldownSeconds,
            () => DateTime.Now,
            collection => log.LogInformation("Timer trigger on unlock: applying wallpaper — collection: {Name}, target: {Target}", collection.Name, collection.Target));
    }

    private void RegisterAwakeReceiver()
    {
        if (_awakeReceiver == null)
        {
            _awakeReceiver = new ScreenAwakeReceiver();
            var filter = new IntentFilter();
            filter.AddAction(Intent.ActionScreenOff);
            filter.AddAction(Intent.ActionUserPresent);
            RegisterReceiverCompat(_awakeReceiver, filter);
        }
    }

    private void RegisterHomeKeyReceiver()
    {
        if (_homeKeyReceiver == null)
        {
            _homeKeyReceiver = new HomeKeyReceiver();
            var filter = new IntentFilter();
            filter.AddAction(Intent.ActionCloseSystemDialogs);

            try
            {
                RegisterReceiverCompat(_homeKeyReceiver, filter);
            }
            catch (Exception ex)
            {
                AndroidLog.For<WallpaperForegroundService>().LogWarning(ex, "Failed to register HomeKeyReceiver — ACTION_CLOSE_SYSTEM_DIALOGS restricted on this device/API level. OnVisible will only fire on unlock.");
                _homeKeyReceiver = null;
            }
        }
    }

    private void RegisterReceiverCompat(BroadcastReceiver receiver, IntentFilter filter)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        }
        else
        {
            RegisterReceiver(receiver, filter);
        }
    }

    private Notification BuildNotification()
    {
        var intent = new Intent(this, typeof(MainActivity));
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(23))
        {
            flags |= PendingIntentFlags.Immutable;
        }
        var pendingIntent = PendingIntent.GetActivity(this, 0, intent, flags);

        var builder = new NotificationCompat.Builder(this, ChannelId);
        builder.SetContentTitle("Screen Painter Active");
        builder.SetContentText("Automatic live wallpaper rotator running in background");
        builder.SetSmallIcon(Resource.Mipmap.appicon);
        builder.SetOngoing(true);
        if (pendingIntent != null)
        {
            builder.SetContentIntent(pendingIntent);
        }
        builder.SetPriority(NotificationCompat.PriorityLow);

        var notification = builder.Build();
        return notification ?? throw new InvalidOperationException("Failed to build notification");
    }

    private void CreateNotificationChannel()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var channel = new NotificationChannel(ChannelId, "Screen Painter Background Engine", NotificationImportance.Low)
            {
                Description = "Keeps Screen Painter live wallpaper rotator active 24/7 in background"
            };

            var manager = (NotificationManager?)GetSystemService(NotificationService);
            manager?.CreateNotificationChannel(channel);
        }
    }

    public override void OnDestroy()
    {
        AndroidLog.For<WallpaperForegroundService>().LogInformation("Foreground service stopping");
        _timerCts?.Cancel();
        _timerCts?.Dispose();
        _timerCts = null;

        // Let the screen-event reader finish instead of leaving it awaiting a channel forever.
        _screenEvents.Writer.TryComplete();

        if (_awakeReceiver != null)
        {
            try
            {
                UnregisterReceiver(_awakeReceiver);
            }
            catch
            {
            }
            _awakeReceiver = null;
        }

        if (_homeKeyReceiver != null)
        {
            try
            {
                UnregisterReceiver(_homeKeyReceiver);
            }
            catch
            {
            }
            _homeKeyReceiver = null;
        }

        if (ReferenceEquals(_instance, this))
            _instance = null;

        // Keep the watchdog alarm chain alive so the service self-heals within one
        // alarm interval if it was killed by the system (low memory, timeout, etc.).
        try
        {
            AlarmReceiver.Schedule(this);
        }
        catch
        {
        }

        base.OnDestroy();
    }
}
#endif
