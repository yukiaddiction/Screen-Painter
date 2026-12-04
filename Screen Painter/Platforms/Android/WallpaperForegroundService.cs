#if ANDROID
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using AndroidX.Core.App;
using Microsoft.Extensions.Logging;
using Screen_Painter.Models;
using Screen_Painter.Services;
using Screen_Painter.Services.Scheduling;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Long-lived host for every rotation trigger (timer polling + Doze-proof timer alarms, screen
/// off/on/unlock, Home key, and OnVisible), so wallpaper work runs outside receivers' ~10s limit.
/// All triggers use UTC timestamps in <see cref="Gate"/> keyed per surface (Home/Lock), enforce
/// <see cref="SchedulePolicy.IsWithinSchedule(WallpaperCollection, DateTime)"/>, and resolve
/// non-overlapping Lock/Home assignments through <see cref="TargetResolutionPolicy"/>.
/// </summary>
[Service(Name = "com.yukiaddiction.screenpainter.WallpaperForegroundService", ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public class WallpaperForegroundService : Service
{
    private const int NotificationId = 1001;
    private const string ChannelId = "screen_painter_service_channel";
    private const double MinimumRotationCooldownSeconds = 2.0;
    private static readonly TimeSpan LauncherCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialUsageLookback = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MaxIncrementalUsageLookback = TimeSpan.FromSeconds(60);
    private const long UsageQueryOverlapMs = 500;

    private ScreenAwakeReceiver? _awakeReceiver;
    private HomeKeyReceiver? _homeKeyReceiver;
    private CancellationTokenSource? _timerCts;
    private readonly object _timerCtsLock = new();
    private CancellationTokenSource _loopWakeCts = new();
    private readonly object _loopWakeLock = new();

    private int _evaluationInProgress;
    private int _evaluationSkipCount;
    private DateTime _lastEvaluationSkipLog = DateTime.MinValue;
    private DateTime _lastNoActiveCollectionsLog = DateTime.MinValue;
    private DateTime _lastIntervalWaitingLog = DateTime.MinValue;
    private int _onVisibleCheckInProgress;

    private readonly object _launcherCacheLock = new();
    private HashSet<string>? _launcherPackages;
    private DateTime _launcherPackagesFetchedUtc = DateTime.MinValue;

    private readonly object _usageLock = new();
    private long _lastUsageEventTimestampMs;
    private string? _currentForegroundPackage;

    private readonly VisibilityTriggerTracker _visibilityTracker = new();
    private readonly ScreenAwakeCycleTracker _screenAwakeTracker = new();

    private readonly Channel<ScreenEventKind> _screenEvents = Channel.CreateBounded<ScreenEventKind>(
        new BoundedChannelOptions(8)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private readonly object _screenEventPumpLock = new();
    private Task? _screenEventPump;
    private readonly object _screenWakeLockLock = new();
    private PowerManager.WakeLock? _screenEventWakeLock;

    private volatile bool _lastKnownActive = true;
    private static volatile WallpaperForegroundService? _instance;

    public static bool IsRunning => _instance != null;

    public static readonly RotationGate Gate = new(new PreferencesRotationStore());

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        _instance = this;
        _visibilityTracker.Initialize(
            screenOn: IsDisplayInteractive(),
            keyguardLocked: IsKeyguardLocked(),
            isLauncherForeground: null);
        CreateNotificationChannel();
        RegisterAwakeReceiver();
        RegisterHomeKeyReceiver();
    }

    /// <summary>
    /// Promotes to foreground and starts the polling loop once. Service callbacks arrive on the main
    /// thread, so repeated starts can't race and need no extra guard.
    /// </summary>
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
            // E.g. ForegroundServiceStartNotAllowedException on Android 12+: stop cleanly and let the
            // watchdog retry rather than crash the process.
            AndroidLog.For<WallpaperForegroundService>().LogError(ex, "StartForeground failed — stopping service, watchdog will retry");
            try { AlarmReceiver.Schedule(this); } catch { }
            StopSelf();

            // Not sticky: the watchdog already restarts us, and a sticky restart only added a duplicate start.
            return StartCommandResult.NotSticky;
        }

        if (_timerCts != null && !_timerCts.IsCancellationRequested)
        {
            AndroidLog.For<WallpaperForegroundService>().LogDebug("Foreground service already running — nudging loop and watchdog");
            SignalLoopWakeup();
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

        // Keeps the loop's storage reads and evaluations off the main thread.
        _ = Task.Run(() => RunBackgroundTimerLoopAsync(loopToken));

        AlarmReceiver.Schedule(this);

        return StartCommandResult.Sticky;
    }

    /// <summary>
    /// Defensive: specialUse isn't time-limited, but if Android 14+ ever times us out, stopping promptly
    /// avoids a ForegroundServiceDidNotStopInTimeException crash; the watchdog restarts us.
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

    /// <summary>Swiping the app from recents may kill the service soon after, so arm the watchdog now.</summary>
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

    /// <summary>
    /// The polling loop: each cycle reads one collection snapshot that drives planning, timer and
    /// OnVisible checks, and arms the Doze-proof timer wakeup alarm. Stops the service when nothing
    /// is enabled, leaving re-checks to the watchdog or launcher.
    /// </summary>
    private async Task RunBackgroundTimerLoopAsync(CancellationToken token)
    {
        int tickCount = 0;
        long elapsedSeconds = 0;

        while (!token.IsCancellationRequested)
        {
            var collections = await GetCollectionsSnapshotAsync();
            if (collections == null)
            {
                if (!await WaitForNextCycleAsync(GetCycleCadence().TimerSeconds, token))
                    break;

                continue;
            }

            var plan = PlanPolling(collections);
            if (!plan.HasEnabled)
            {
                AndroidLog.For<WallpaperForegroundService>().LogInformation("No enabled collections — stopping foreground service; watchdog will restart when enabled");
                AlarmReceiver.CancelTimerWakeup(this);
                StopSelf();
                return;
            }

            try
            {
                await EvaluateTimerRotationsAsync(collections);
            }
            catch (Exception ex)
            {
                AndroidLog.For<WallpaperForegroundService>().LogError(ex, "Timer loop error");
            }

            // Home OnVisible UsageEvents polling only matters while the screen is on and unlocked.
            bool screenOn = _visibilityTracker.IsScreenOn;
            bool keyguardLocked = IsKeyguardLocked();
            if (plan.HasHomeOnVisible && screenOn && !keyguardLocked)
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

            int delaySeconds = GetCycleDelaySeconds(plan, screenOn, keyguardLocked);
            if (!await WaitForNextCycleAsync(delaySeconds, token))
                break;

            tickCount++;
            elapsedSeconds += delaySeconds;
            if (tickCount % 60 == 0)
            {
                AndroidLog.For<WallpaperForegroundService>().LogInformation("Polling heartbeat — {Minutes} minutes elapsed, {Rotations} tracked surfaces",
                    elapsedSeconds / 60,
                    Gate.Count);
            }
        }
    }

    /// <summary>Null means the scheduler is unresolved or the read failed, and the cycle should be retried.</summary>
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
        var validIds = collections.Select(c => c.Id).ToList();

        Gate.PruneToValidIds(validIds);
        _screenAwakeTracker.Prune(validIds);

        _lastKnownActive = hasEnabled;
        return new PollingPlan(
            HasEnabled: hasEnabled,
            HasTimer: collections.Any(c => c.IsEnabled && c.IsTimerEnabled),
            HasHomeOnVisible: collections.Any(c =>
                c.IsEnabled &&
                c.OnVisibleMode != OnVisibleMode.None &&
                (c.Target == TargetScreen.Home || c.Target == TargetScreen.Both)));
    }

    private sealed record PollingPlan(bool HasEnabled, bool HasTimer, bool HasHomeOnVisible);

    private static readonly ForegroundServiceSettings FallbackForegroundServiceSettings = new();

    /// <summary>Non-positive or missing settings fall back to shipped defaults so a bad appsettings entry can't busy-spin the loop.</summary>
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
    /// Fast OnVisible polling runs only while the screen is on and unlocked; while sleeping or locked,
    /// the loop backs off to idle because AlarmManager handles Doze-proof timer wakeups.
    /// </summary>
    private static int GetCycleDelaySeconds(PollingPlan plan, bool screenOn, bool keyguardLocked)
    {
        var cadence = GetCycleCadence();

        if (plan.HasHomeOnVisible && screenOn && !keyguardLocked)
        {
            return plan.HasTimer
                ? Math.Min(cadence.TimerSeconds, cadence.OnVisibleSeconds)
                : cadence.OnVisibleSeconds;
        }

        if (plan.HasTimer && screenOn)
            return cadence.TimerSeconds;

        return cadence.IdleSeconds;
    }

    private void SignalLoopWakeup()
    {
        CancellationTokenSource old;
        lock (_loopWakeLock)
        {
            old = _loopWakeCts;
            _loopWakeCts = new CancellationTokenSource();
        }

        try { old.Cancel(); } catch { }
        try { old.Dispose(); } catch { }
    }

    /// <summary>Returns false only when the service loop token itself was cancelled.</summary>
    private async Task<bool> WaitForNextCycleAsync(int delaySeconds, CancellationToken loopToken)
    {
        CancellationToken wakeToken;
        lock (_loopWakeLock)
        {
            wakeToken = _loopWakeCts.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(loopToken, wakeToken);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, delaySeconds)), linked.Token);
            return true;
        }
        catch (System.OperationCanceledException)
        {
            return !loopToken.IsCancellationRequested;
        }
    }

    /// <summary>
    /// Rotates due timer collections within their schedule windows using UTC timestamps.
    /// Lock surfaces rotate immediately even while locked; Home surfaces defer until unlock.
    /// Always re-arms the Doze-proof timer wakeup alarm for the next due instant.
    /// </summary>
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
        PowerManager.WakeLock? applyWakeLock = null;
        try
        {
            var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
            if (rotationService == null)
            {
                log.LogWarning("Timer eval skipped — services not available");
                return;
            }

            var nowUtc = DateTime.UtcNow;
            var localNow = DateTime.Now;

            var enabledTimers = collections.Where(c => c.IsEnabled && c.IsTimerEnabled).ToList();
            if (!enabledTimers.Any())
            {
                AlarmReceiver.CancelTimerWakeup(this);
                var now = DateTime.UtcNow;
                if ((now - _lastNoActiveCollectionsLog).TotalMinutes >= 5)
                {
                    log.LogDebug("Timer eval — no enabled timer collections (total: {Total}, enabled: {Enabled})",
                        collections.Count, collections.Count(c => c.IsEnabled));
                    _lastNoActiveCollectionsLog = now;
                }
                return;
            }

            if (!IsUserUnlocked())
            {
                log.LogDebug("Timer eval deferred — device still in Direct Boot (user not unlocked)");
                ScheduleNextTimerAlarm(enabledTimers, nowUtc, localNow);
                return;
            }

            var scheduledTimers = enabledTimers
                .Where(c => SchedulePolicy.IsWithinSchedule(c, localNow))
                .ToList();

            var assignments = TargetResolutionPolicy.Resolve(scheduledTimers, TargetScreen.Both);
            bool isKeyguardLocked = IsKeyguardLocked();

            var dueApplies = new List<(WallpaperCollection Collection, TargetScreen Target)>(assignments.Count);
            int deferred = 0;

            foreach (var assignment in assignments)
            {
                var c = assignment.Collection;
                switch (assignment.EffectiveTarget)
                {
                    case TargetScreen.Lock:
                        if (Gate.ShouldRotateTimerSurface(c, TargetScreen.Lock, nowUtc))
                            dueApplies.Add((c, TargetScreen.Lock));
                        break;

                    case TargetScreen.Home:
                        if (Gate.ShouldRotateTimerSurface(c, TargetScreen.Home, nowUtc))
                        {
                            if (isKeyguardLocked)
                            {
                                log.LogDebug("Timer Home rotation deferred (keyguard locked) — collection: {Name}", c.Name);
                                deferred++;
                            }
                            else
                            {
                                dueApplies.Add((c, TargetScreen.Home));
                            }
                        }
                        break;

                    case TargetScreen.Both:
                        bool lockDue = Gate.ShouldRotateTimerSurface(c, TargetScreen.Lock, nowUtc);
                        bool homeDue = Gate.ShouldRotateTimerSurface(c, TargetScreen.Home, nowUtc);

                        if (lockDue && homeDue && !isKeyguardLocked)
                        {
                            dueApplies.Add((c, TargetScreen.Both));
                        }
                        else
                        {
                            if (lockDue)
                                dueApplies.Add((c, TargetScreen.Lock));

                            if (homeDue)
                            {
                                if (isKeyguardLocked)
                                {
                                    log.LogDebug("Timer Home half deferred (keyguard locked; Lock half runs now) — collection: {Name}", c.Name);
                                    deferred++;
                                }
                                else
                                {
                                    dueApplies.Add((c, TargetScreen.Home));
                                }
                            }
                        }
                        break;
                }
            }

            int rotated = 0;
            int cooldownSkip = 0;

            if (dueApplies.Count > 0)
            {
                applyWakeLock = AcquireOneShotWakeLock("TimerApply", log);

                foreach (var (collection, target) in dueApplies)
                {
                    if (!TryClaimTarget(collection.Id, target, MinimumRotationCooldownSeconds, DateTime.UtcNow))
                    {
                        cooldownSkip++;
                        continue;
                    }

                    log.LogInformation("Timer trigger: applying wallpaper — collection: {Name}, target: {Target}",
                        collection.Name, target);
                    if (await RotateAndCommitAsync(rotationService, collection, target, log))
                        rotated++;
                }
            }

            if (rotated > 0 || deferred > 0 || cooldownSkip > 0)
            {
                log.LogInformation("Timer check result — rotated: {Rotated}, keyguard-deferred: {Deferred}, cooldown-skipped: {Cooldown}, active scheduled: {Total}",
                    rotated, deferred, cooldownSkip, scheduledTimers.Count);
            }
            else
            {
                var now = DateTime.UtcNow;
                if ((now - _lastIntervalWaitingLog).TotalMinutes >= 5)
                {
                    log.LogInformation("Timer eval — {Count} enabled timer collection(s) waiting for interval or schedule window",
                        enabledTimers.Count);
                    _lastIntervalWaitingLog = now;
                }
            }

            ScheduleNextTimerAlarm(enabledTimers, DateTime.UtcNow, DateTime.Now);
        }
        finally
        {
            ReleaseWakeLock(applyWakeLock, log);
            Interlocked.Exchange(ref _evaluationInProgress, 0);
        }
    }

    private void ScheduleNextTimerAlarm(List<WallpaperCollection> enabledTimers, DateTime nowUtc, DateTime localNow)
    {
        DateTime? earliestDueUtc = null;

        foreach (var collection in enabledTimers)
        {
            var surfaces = collection.Target switch
            {
                TargetScreen.Home => new[] { TargetScreen.Home },
                TargetScreen.Lock => new[] { TargetScreen.Lock },
                _ => new[] { TargetScreen.Home, TargetScreen.Lock }
            };

            foreach (var surface in surfaces)
            {
                var lastUtc = Gate.GetLastCommittedUtc(RotationGateKeys.ForSurface(collection.Id, surface));
                var dueUtc = SchedulePolicy.ComputeNextTimerDueUtc(collection, lastUtc, nowUtc, localNow);
                if (!dueUtc.HasValue)
                    continue;

                // If a Home surface is already overdue solely because keyguard is locked, avoid a
                // 1-second alarm spin; UserPresent will apply it immediately on unlock.
                if (dueUtc.Value <= nowUtc && surface == TargetScreen.Home && IsKeyguardLocked())
                    continue;

                if (!earliestDueUtc.HasValue || dueUtc.Value < earliestDueUtc.Value)
                    earliestDueUtc = dueUtc.Value;
            }
        }

        if (earliestDueUtc.HasValue)
        {
            // Floor at 5s in the future so an immediate retry doesn't hot-loop AlarmManager.
            var minFireUtc = nowUtc.AddSeconds(5);
            AlarmReceiver.ScheduleTimerWakeup(this, earliestDueUtc.Value < minFireUtc ? minFireUtc : earliestDueUtc.Value);
        }
        else
        {
            AlarmReceiver.CancelTimerWakeup(this);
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

    private bool IsDisplayInteractive()
    {
        try
        {
            var powerManager = (PowerManager?)GetSystemService(PowerService);
            return powerManager?.IsInteractive ?? true;
        }
        catch
        {
            return true;
        }
    }

    private bool IsUserUnlocked()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(24))
            return true;

        try
        {
            var userManager = (UserManager?)GetSystemService(UserService);
            return userManager?.IsUserUnlocked ?? true;
        }
        catch
        {
            return true;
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

    /// <summary>
    /// Discovers home launcher packages using both default resolution and full HOME intent query
    /// (requires &lt;queries&gt; for ACTION_MAIN/CATEGORY_HOME on API 30+). Refreshes periodically
    /// and never permanently caches an empty set.
    /// </summary>
    private HashSet<string> GetLauncherPackages()
    {
        lock (_launcherCacheLock)
        {
            if (_launcherPackages != null &&
                _launcherPackages.Count > 0 &&
                DateTime.UtcNow - _launcherPackagesFetchedUtc < LauncherCacheTtl)
            {
                return _launcherPackages;
            }
        }

        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var pm = PackageManager;
            if (pm != null)
            {
                var intent = new Intent(Intent.ActionMain);
                intent.AddCategory(Intent.CategoryHome);

                var defaultInfo = pm.ResolveActivity(intent, PackageInfoFlags.MatchDefaultOnly);
                if (!string.IsNullOrEmpty(defaultInfo?.ActivityInfo?.PackageName) &&
                    !string.Equals(defaultInfo.ActivityInfo.PackageName, "android", StringComparison.OrdinalIgnoreCase))
                {
                    packages.Add(defaultInfo.ActivityInfo.PackageName);
                }

                var resolveInfoList = pm.QueryIntentActivities(intent, PackageInfoFlags.MatchDefaultOnly);
                if (resolveInfoList != null)
                {
                    foreach (var ri in resolveInfoList)
                    {
                        if (!string.IsNullOrEmpty(ri.ActivityInfo?.PackageName))
                            packages.Add(ri.ActivityInfo.PackageName);
                    }
                }

                if (packages.Count == 0)
                {
                    var allInfoList = pm.QueryIntentActivities(intent, PackageInfoFlags.MatchAll);
                    if (allInfoList != null)
                    {
                        foreach (var ri in allInfoList)
                        {
                            if (!string.IsNullOrEmpty(ri.ActivityInfo?.PackageName))
                                packages.Add(ri.ActivityInfo.PackageName);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AndroidLog.For<WallpaperForegroundService>().LogWarning(ex, "Failed to query launcher packages");
        }

        if (packages.Count > 0)
        {
            lock (_launcherCacheLock)
            {
                _launcherPackages = packages;
                _launcherPackagesFetchedUtc = DateTime.UtcNow;
            }
        }

        return packages;
    }

    /// <summary>
    /// Incrementally advances the UsageEvents cursor and returns the latest non-transient foreground
    /// package. Keeps the last known package across idle ticks so staying &gt;10 minutes in one app
    /// or on the launcher never loses foreground state.
    /// </summary>
    private string? SampleForegroundPackage(ILogger log)
    {
        var usageStatsManager = (UsageStatsManager?)GetSystemService(UsageStatsService);
        if (usageStatsManager == null)
            return null;

        long endTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long beginTime;
        lock (_usageLock)
        {
            if (_lastUsageEventTimestampMs <= 0 || endTime - _lastUsageEventTimestampMs > (long)InitialUsageLookback.TotalMilliseconds)
                beginTime = endTime - (long)InitialUsageLookback.TotalMilliseconds;
            else
                beginTime = Math.Max(endTime - (long)MaxIncrementalUsageLookback.TotalMilliseconds, _lastUsageEventTimestampMs - UsageQueryOverlapMs);
        }

        string? latestPkg = null;
        long latestPkgStamp = long.MinValue;
        long maxEventStamp = beginTime;

        try
        {
            var events = usageStatsManager.QueryEvents(beginTime, endTime);
            if (events != null)
            {
                var evt = new UsageEvents.Event();
                while (events.HasNextEvent)
                {
                    events.GetNextEvent(evt);

                    if (evt.TimeStamp > maxEventStamp)
                        maxEventStamp = evt.TimeStamp;

                    var package = evt.PackageName;
                    if (VisibilityTriggerTracker.IsTransientPackage(package))
                        continue;

#pragma warning disable CA1416, CA1422
                    bool cameToFront = evt.EventType == UsageEventType.ActivityResumed ||
                                       evt.EventType == UsageEventType.MoveToForeground;
#pragma warning restore CA1416, CA1422

                    if (!cameToFront)
                        continue;

                    if (evt.TimeStamp >= latestPkgStamp)
                    {
                        latestPkgStamp = evt.TimeStamp;
                        latestPkg = package;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "UsageEvents incremental scan failed");
        }

        lock (_usageLock)
        {
            if (maxEventStamp > _lastUsageEventTimestampMs)
                _lastUsageEventTimestampMs = maxEventStamp;
            else if (_lastUsageEventTimestampMs == 0)
                _lastUsageEventTimestampMs = endTime;

            if (!string.IsNullOrEmpty(latestPkg))
                _currentForegroundPackage = latestPkg;

            return _currentForegroundPackage;
        }
    }

    /// <summary>
    /// Polled Home OnVisible detection: Reveal fires on an app-to-launcher transition, Hide on
    /// launcher-to-app, tracked cleanly via <see cref="VisibilityTriggerTracker"/>.
    /// </summary>
    private async Task EvaluateOnVisibleHomeTriggerAsync(List<WallpaperCollection> collections)
    {
        if (Interlocked.Exchange(ref _onVisibleCheckInProgress, 1) == 1)
            return;

        var log = AndroidLog.For<WallpaperForegroundService>();
        try
        {
            if (IsKeyguardLocked())
                return;

            if (!HasUsageStatsPermission())
            {
                log.LogDebug("OnVisible poll skipped — PACKAGE_USAGE_STATS not granted");
                return;
            }

            var launcherPackages = GetLauncherPackages();
            if (launcherPackages.Count == 0)
            {
                log.LogWarning("OnVisible poll skipped — no launcher packages resolved");
                return;
            }

            var foregroundPkg = SampleForegroundPackage(log);
            if (string.IsNullOrEmpty(foregroundPkg))
                return;

            var transition = _visibilityTracker.OnForegroundPackage(foregroundPkg, launcherPackages);
            if (transition.HomeAction == OnVisibleMode.None)
                return;

            var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
            if (rotationService == null)
                return;

            log.LogInformation("OnVisible Home ({Mode}): foreground={Package}", transition.HomeAction, foregroundPkg);
            await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, transition.HomeAction, TargetScreen.Home);
        }
        finally
        {
            Interlocked.Exchange(ref _onVisibleCheckInProgress, 0);
        }
    }

    private static bool TryClaimTarget(string collectionId, TargetScreen target, double cooldownSeconds, DateTime nowUtc)
    {
        if (target == TargetScreen.Both)
        {
            var homeKey = RotationGateKeys.ForSurface(collectionId, TargetScreen.Home);
            var lockKey = RotationGateKeys.ForSurface(collectionId, TargetScreen.Lock);

            if (!Gate.TryBeginRotation(homeKey, cooldownSeconds, nowUtc))
                return false;

            if (!Gate.TryBeginRotation(lockKey, cooldownSeconds, nowUtc))
            {
                Gate.ReleaseClaim(homeKey);
                return false;
            }

            return true;
        }

        return Gate.TryBeginRotation(RotationGateKeys.ForSurface(collectionId, target), cooldownSeconds, nowUtc);
    }

    private static void CommitTarget(string collectionId, TargetScreen target, DateTime nowUtc)
    {
        if (target == TargetScreen.Both)
        {
            Gate.CommitRotation(RotationGateKeys.ForSurface(collectionId, TargetScreen.Home), nowUtc);
            Gate.CommitRotation(RotationGateKeys.ForSurface(collectionId, TargetScreen.Lock), nowUtc);
            return;
        }

        Gate.CommitRotation(RotationGateKeys.ForSurface(collectionId, target), nowUtc);
    }

    private static void ReleaseTarget(string collectionId, TargetScreen target)
    {
        if (target == TargetScreen.Both)
        {
            Gate.ReleaseClaim(RotationGateKeys.ForSurface(collectionId, TargetScreen.Home));
            Gate.ReleaseClaim(RotationGateKeys.ForSurface(collectionId, TargetScreen.Lock));
            return;
        }

        Gate.ReleaseClaim(RotationGateKeys.ForSurface(collectionId, target));
    }

    /// <summary>
    /// Commits the claim only when a wallpaper was actually applied; otherwise releases the claim
    /// (restoring any prior committed timestamp) so retries are not blocked by a failed apply.
    /// </summary>
    private static async Task<bool> RotateAndCommitAsync(
        IWallpaperRotationService rotationService,
        WallpaperCollection collection,
        TargetScreen target,
        ILogger log)
    {
        try
        {
            bool applied = await rotationService.RotateCollectionWallpaperAsync(collection, target, fastApply: true);
            if (applied)
            {
                CommitTarget(collection.Id, target, DateTime.UtcNow);
                return true;
            }

            ReleaseTarget(collection.Id, target);
            log.LogWarning("Rotation produced no applied wallpaper for {Name} ({Target}) — claim released", collection.Name, target);
            return false;
        }
        catch (Exception ex)
        {
            ReleaseTarget(collection.Id, target);
            log.LogWarning(ex, "Rotation threw for collection {Name} ({Target}) — claim released", collection.Name, target);
            return false;
        }
    }

    /// <summary>Returns false when no live service instance exists, so the receiver can log the drop.</summary>
    public static bool NotifyScreenEvent(ScreenEventKind kind)
    {
        var instance = _instance;
        if (instance == null)
            return false;

        instance.HandleScreenEvent(kind);
        return true;
    }

    /// <summary>Returns false when no live service instance exists, so the receiver can log the drop.</summary>
    public static bool NotifyHomeKeyEvent()
    {
        var instance = _instance;
        if (instance == null)
            return false;

        instance.HandleHomeKeyEvent();
        return true;
    }

    /// <summary>
    /// Wakes the live service from a Doze-proof timer alarm with a synchronous WakeLock acquired
    /// before BroadcastReceiver.OnReceive returns.
    /// </summary>
    public static bool NotifyTimerAlarmTick()
    {
        var instance = _instance;
        if (instance == null)
            return false;

        instance.HandleTimerAlarmTick();
        return true;
    }

    /// <summary>Wakes the loop immediately so newly saved or enabled collections take effect without delay.</summary>
    public static void NotifyConfigurationChanged()
    {
        var instance = _instance;
        if (instance == null)
            return;

        instance._lastKnownActive = true;
        instance.SignalLoopWakeup();
    }

    private void HandleTimerAlarmTick()
    {
        var log = AndroidLog.For<WallpaperForegroundService>();
        var wakeLock = AcquireOneShotWakeLock("TimerAlarm", log);

        _ = Task.Run(async () =>
        {
            try
            {
                var collections = await GetCollectionsSnapshotAsync();
                if (collections != null)
                {
                    PlanPolling(collections);
                    await EvaluateTimerRotationsAsync(collections);
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Timer alarm tick processing error");
            }
            finally
            {
                ReleaseWakeLock(wakeLock, log);
            }
        });
    }

    private void HandleHomeKeyEvent()
    {
        var log = AndroidLog.For<WallpaperForegroundService>();
        var wakeLock = AcquireOneShotWakeLock("HomeKey", log);

        _ = Task.Run(async () =>
        {
            try
            {
                var transition = _visibilityTracker.OnHomeKeyPressed();
                if (transition.HomeAction != OnVisibleMode.Reveal)
                    return;

                var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
                var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();

                if (rotationService == null || scheduler == null)
                {
                    log.LogWarning("Home key event skipped — services not available");
                    return;
                }

                var collections = await scheduler.GetAllCollectionsAsync();
                await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, OnVisibleMode.Reveal, TargetScreen.Home);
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
        OnVisibleMode mode,
        TargetScreen surfaceScope)
    {
        if (mode == OnVisibleMode.None)
            return;

        var localNow = DateTime.Now;
        var eligible = collections
            .Where(c => c.IsEnabled &&
                        c.OnVisibleMode == mode &&
                        SchedulePolicy.IsWithinSchedule(c, localNow))
            .ToList();

        var assignments = TargetResolutionPolicy.Resolve(eligible, surfaceScope);
        if (assignments.Count == 0)
        {
            log.LogDebug("OnVisible ({Mode}, {Scope}): no eligible scheduled collections", mode, surfaceScope);
            return;
        }

        foreach (var assignment in assignments)
        {
            if (!TryClaimTarget(assignment.Collection.Id, assignment.EffectiveTarget, MinimumRotationCooldownSeconds, DateTime.UtcNow))
            {
                log.LogDebug("OnVisible ({Mode}) skipped (cooldown) — collection: {Name}, target: {Target}",
                    mode, assignment.Collection.Name, assignment.EffectiveTarget);
                continue;
            }

            log.LogInformation("OnVisible ({Mode}): applying wallpaper — collection: {Name}, target: {Target}",
                mode, assignment.Collection.Name, assignment.EffectiveTarget);
            await RotateAndCommitAsync(rotationService, assignment.Collection, assignment.EffectiveTarget, log);
        }
    }

    /// <summary>
    /// Synchronously acquires a partial WakeLock before BroadcastReceiver.OnReceive returns, then
    /// queues the event into the ordered channel so Android cannot suspend the CPU mid-handoff.
    /// </summary>
    private void HandleScreenEvent(ScreenEventKind kind)
    {
        var log = AndroidLog.For<WallpaperForegroundService>();

        if (!_lastKnownActive)
        {
            log.LogDebug("Screen event {Event} ignored — no enabled collections", kind);
            return;
        }

        AcquireOrExtendScreenWakeLock(log);
        EnsureScreenEventPump();
        _screenEvents.Writer.TryWrite(kind);
    }

    private void EnsureScreenEventPump()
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
            await foreach (var kind in _screenEvents.Reader.ReadAllAsync())
            {
                try
                {
                    await ProcessScreenEventAsync(kind, log);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "Screen event {Event} processing error", kind);
                }
                finally
                {
                    ReleaseScreenWakeLockIfIdle(log);
                }
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Screen event pump stopped");
        }
        finally
        {
            ForceReleaseScreenWakeLock(log);
        }
    }

    private void AcquireOrExtendScreenWakeLock(ILogger log)
    {
        lock (_screenWakeLockLock)
        {
            try
            {
                if (_screenEventWakeLock == null)
                {
                    var powerManager = (PowerManager?)GetSystemService(PowerService);
                    _screenEventWakeLock = powerManager?.NewWakeLock(
                        WakeLockFlags.Partial,
                        "ScreenPainter:ScreenEventPump");
                    _screenEventWakeLock?.SetReferenceCounted(false);
                }

                _screenEventWakeLock?.Acquire(AppConstants.WakeLockTimeoutMs);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Screen-event WakeLock acquire failed");
            }
        }
    }

    private void ReleaseScreenWakeLockIfIdle(ILogger log)
    {
        lock (_screenWakeLockLock)
        {
            if (_screenEvents.Reader.Count > 0)
                return;

            ReleaseWakeLock(_screenEventWakeLock, log);
        }
    }

    private void ForceReleaseScreenWakeLock(ILogger log)
    {
        lock (_screenWakeLockLock)
        {
            ReleaseWakeLock(_screenEventWakeLock, log);
            _screenEventWakeLock = null;
        }
    }

    private PowerManager.WakeLock? AcquireOneShotWakeLock(string tag, ILogger log)
    {
        try
        {
            var powerManager = (PowerManager?)GetSystemService(PowerService);
            var wakeLock = powerManager?.NewWakeLock(
                WakeLockFlags.Partial,
                $"ScreenPainter:{tag}:{Guid.NewGuid()}");
            wakeLock?.SetReferenceCounted(false);
            wakeLock?.Acquire(AppConstants.WakeLockTimeoutMs);
            return wakeLock;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "WakeLock ({Tag}) acquire failed", tag);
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
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "WakeLock release failed");
        }
    }

    private async Task ProcessScreenEventAsync(ScreenEventKind kind, ILogger log)
    {
        var rotationService = ServiceAccessor.GetService<IWallpaperRotationService>();
        var scheduler = ServiceAccessor.GetService<ICollectionScheduler>();

        if (rotationService == null || scheduler == null)
        {
            log.LogWarning("Screen event {Event} skipped — services not available", kind);
            return;
        }

        if (!IsUserUnlocked())
        {
            log.LogDebug("Screen event {Event} skipped — user storage still locked", kind);
            return;
        }

        var collections = await scheduler.GetAllCollectionsAsync();

        switch (kind)
        {
            case ScreenEventKind.ScreenOff:
            {
                _screenAwakeTracker.BeginSleepCycle();
                await ApplyScreenAwakeWallpapersAsync(collections, rotationService, log);

                var transition = _visibilityTracker.OnScreenOff();
                await ApplyVisibilityTransitionAsync(collections, rotationService, log, transition);
                break;
            }

            case ScreenEventKind.ScreenOn:
            {
                bool locked = IsKeyguardLocked();
                var transition = _visibilityTracker.OnScreenOn(locked);
                await ApplyVisibilityTransitionAsync(collections, rotationService, log, transition);
                SignalLoopWakeup();
                break;
            }

            case ScreenEventKind.UserPresent:
            {
                await ApplyScreenAwakeFailSafeAsync(collections, rotationService, log);
                _screenAwakeTracker.CompleteUnlockCycle();

                await ApplyDeferredTimerRotationsAsync(collections, rotationService, log);

                bool? isLauncherNow = ResolveIsLauncherOnUnlock(log);
                var transition = _visibilityTracker.OnUserPresent(isLauncherNow);
                await ApplyVisibilityTransitionAsync(collections, rotationService, log, transition);

                SignalLoopWakeup();
                break;
            }
        }
    }

    private bool? ResolveIsLauncherOnUnlock(ILogger log)
    {
        if (!HasUsageStatsPermission())
            return true; // Graceful fallback when Usage Access wasn't granted.

        var launchers = GetLauncherPackages();
        if (launchers.Count == 0)
            return true;

        var pkg = SampleForegroundPackage(log);
        if (string.IsNullOrEmpty(pkg))
            return null;

        return launchers.Contains(pkg);
    }

    private static async Task ApplyVisibilityTransitionAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log,
        VisibilityTransition transition)
    {
        if (transition.LockAction != OnVisibleMode.None)
            await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, transition.LockAction, TargetScreen.Lock);

        if (transition.HomeAction != OnVisibleMode.None)
            await ApplyOnVisibleWallpapersAsync(collections, rotationService, log, transition.HomeAction, TargetScreen.Home);
    }

    private async Task ApplyScreenAwakeWallpapersAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log)
    {
        var localNow = DateTime.Now;
        var eligible = collections
            .Where(c => c.IsEnabled &&
                        c.IsScreenAwakeEnabled &&
                        SchedulePolicy.IsWithinSchedule(c, localNow))
            .ToList();

        var assignments = TargetResolutionPolicy.Resolve(eligible, TargetScreen.Both);
        if (assignments.Count == 0)
        {
            log.LogDebug("ScreenOff: no active scheduled ScreenAwake collections");
            return;
        }

        foreach (var assignment in assignments)
        {
            if (!TryClaimTarget(assignment.Collection.Id, assignment.EffectiveTarget, MinimumRotationCooldownSeconds, DateTime.UtcNow))
            {
                log.LogInformation("ScreenAwake skipped (cooldown) — collection: {Name}, target: {Target}",
                    assignment.Collection.Name, assignment.EffectiveTarget);
                continue;
            }

            log.LogInformation("ScreenAwake trigger: applying wallpaper — collection: {Name}, target: {Target}",
                assignment.Collection.Name, assignment.EffectiveTarget);

            if (await RotateAndCommitAsync(rotationService, assignment.Collection, assignment.EffectiveTarget, log))
            {
                RecordScreenOffSuccess(assignment.Collection.Id, assignment.EffectiveTarget);
            }
        }
    }

    private void RecordScreenOffSuccess(string collectionId, TargetScreen target)
    {
        if (target == TargetScreen.Both)
        {
            _screenAwakeTracker.RecordScreenOffRotation(RotationGateKeys.ForSurface(collectionId, TargetScreen.Home));
            _screenAwakeTracker.RecordScreenOffRotation(RotationGateKeys.ForSurface(collectionId, TargetScreen.Lock));
            return;
        }

        _screenAwakeTracker.RecordScreenOffRotation(RotationGateKeys.ForSurface(collectionId, target));
    }

    private async Task ApplyScreenAwakeFailSafeAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log)
    {
        var localNow = DateTime.Now;
        var eligible = collections
            .Where(c => c.IsEnabled &&
                        c.IsScreenAwakeEnabled &&
                        SchedulePolicy.IsWithinSchedule(c, localNow))
            .ToList();

        var assignments = TargetResolutionPolicy.Resolve(eligible, TargetScreen.Both);
        foreach (var assignment in assignments)
        {
            var neededTarget = ResolveFailSafeTarget(assignment.Collection.Id, assignment.EffectiveTarget);
            if (!neededTarget.HasValue)
            {
                log.LogDebug("ScreenAwake fail-safe skipped (already rotated on ScreenOff) — collection: {Name}",
                    assignment.Collection.Name);
                continue;
            }

            if (!TryClaimTarget(assignment.Collection.Id, neededTarget.Value, MinimumRotationCooldownSeconds, DateTime.UtcNow))
                continue;

            log.LogInformation("ScreenAwake fail-safe: applying wallpaper — collection: {Name}, target: {Target}",
                assignment.Collection.Name, neededTarget.Value);
            await RotateAndCommitAsync(rotationService, assignment.Collection, neededTarget.Value, log);
        }
    }

    private TargetScreen? ResolveFailSafeTarget(string collectionId, TargetScreen effectiveTarget)
    {
        if (effectiveTarget == TargetScreen.Both)
        {
            bool homeNeeded = _screenAwakeTracker.NeedsUnlockFailSafe(RotationGateKeys.ForSurface(collectionId, TargetScreen.Home));
            bool lockNeeded = _screenAwakeTracker.NeedsUnlockFailSafe(RotationGateKeys.ForSurface(collectionId, TargetScreen.Lock));
            if (homeNeeded && lockNeeded) return TargetScreen.Both;
            if (homeNeeded) return TargetScreen.Home;
            if (lockNeeded) return TargetScreen.Lock;
            return null;
        }

        return _screenAwakeTracker.NeedsUnlockFailSafe(RotationGateKeys.ForSurface(collectionId, effectiveTarget))
            ? effectiveTarget
            : null;
    }

    private async Task ApplyDeferredTimerRotationsAsync(
        List<WallpaperCollection> collections,
        IWallpaperRotationService rotationService,
        ILogger log)
    {
        var nowUtc = DateTime.UtcNow;
        var localNow = DateTime.Now;
        var enabledTimers = collections.Where(c => c.IsEnabled && c.IsTimerEnabled).ToList();
        var eligible = enabledTimers
            .Where(c => SchedulePolicy.IsWithinSchedule(c, localNow))
            .ToList();

        var assignments = TargetResolutionPolicy.Resolve(eligible, TargetScreen.Both);
        bool anyRotated = false;

        foreach (var assignment in assignments)
        {
            var c = assignment.Collection;
            TargetScreen? dueTarget = assignment.EffectiveTarget switch
            {
                TargetScreen.Home => Gate.ShouldRotateTimerSurface(c, TargetScreen.Home, nowUtc) ? TargetScreen.Home : null,
                TargetScreen.Lock => Gate.ShouldRotateTimerSurface(c, TargetScreen.Lock, nowUtc) ? TargetScreen.Lock : null,
                TargetScreen.Both => ResolveDueBothTarget(c, nowUtc),
                _ => null
            };

            if (!dueTarget.HasValue)
                continue;

            if (!TryClaimTarget(c.Id, dueTarget.Value, MinimumRotationCooldownSeconds, DateTime.UtcNow))
                continue;

            log.LogInformation("Timer trigger on unlock: applying wallpaper — collection: {Name}, target: {Target}",
                c.Name, dueTarget.Value);
            if (await RotateAndCommitAsync(rotationService, c, dueTarget.Value, log))
                anyRotated = true;
        }

        if (anyRotated || enabledTimers.Count > 0)
            ScheduleNextTimerAlarm(enabledTimers, DateTime.UtcNow, DateTime.Now);
    }

    private static TargetScreen? ResolveDueBothTarget(WallpaperCollection collection, DateTime nowUtc)
    {
        bool homeDue = Gate.ShouldRotateTimerSurface(collection, TargetScreen.Home, nowUtc);
        bool lockDue = Gate.ShouldRotateTimerSurface(collection, TargetScreen.Lock, nowUtc);
        if (homeDue && lockDue) return TargetScreen.Both;
        if (homeDue) return TargetScreen.Home;
        if (lockDue) return TargetScreen.Lock;
        return null;
    }

    private void RegisterAwakeReceiver()
    {
        if (_awakeReceiver == null)
        {
            _awakeReceiver = new ScreenAwakeReceiver();
            var filter = new IntentFilter();
            filter.AddAction(Intent.ActionScreenOff);
            filter.AddAction(Intent.ActionScreenOn);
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
                AndroidLog.For<WallpaperForegroundService>().LogWarning(ex, "Failed to register HomeKeyReceiver — ACTION_CLOSE_SYSTEM_DIALOGS restricted on this device/API level. OnVisible relies on UsageEvents polling.");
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
        builder.SetContentText("Automatic wallpaper rotator running in background");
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
                Description = "Keeps Screen Painter wallpaper rotator active 24/7 in background"
            };

            var manager = (NotificationManager?)GetSystemService(NotificationService);
            manager?.CreateNotificationChannel(channel);
        }
    }

    public override void OnDestroy()
    {
        AndroidLog.For<WallpaperForegroundService>().LogInformation("Foreground service stopping");
        lock (_timerCtsLock)
        {
            _timerCts?.Cancel();
            _timerCts?.Dispose();
            _timerCts = null;
        }

        SignalLoopWakeup();

        // Lets the screen-event reader exit instead of awaiting forever.
        _screenEvents.Writer.TryComplete();
        ForceReleaseScreenWakeLock(AndroidLog.For<WallpaperForegroundService>());

        if (_awakeReceiver != null)
        {
            try { UnregisterReceiver(_awakeReceiver); } catch { }
            _awakeReceiver = null;
        }

        if (_homeKeyReceiver != null)
        {
            try { UnregisterReceiver(_homeKeyReceiver); } catch { }
            _homeKeyReceiver = null;
        }

        if (ReferenceEquals(_instance, this))
            _instance = null;

        // Keeps the watchdog chain alive so a system-killed service self-heals within one interval.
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
