using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Default <see cref="IPermissionService"/>. Android is the only target that rotates wallpapers, so
/// the Android-only settings screens (All Files Access, battery optimisation, exact alarms, usage
/// access) still live behind <c>#if ANDROID</c> here. They belong in a
/// <c>Platforms/Android</c> implementation once <c>MauiProgram</c> binds <see cref="IPermissionService"/>
/// to one; this class is the shared default until then.
/// </summary>
public sealed class DefaultPermissionService : IPermissionService
{
    private const int Completed = 1;

    // One walkthrough per app session: the view models are transient, so an instance flag
    // re-prompted on every Browse/Rotation appearance. The gate also stops two pages that appear
    // together from opening the same dialogs twice.
    private static readonly SemaphoreSlim PromptGate = new(1, 1);
    private static int _promptFlowCompleted;

    private readonly IDialogService _dialogs;

    public DefaultPermissionService(IDialogService? dialogs = null)
    {
        _dialogs = dialogs ?? new ShellDialogService();
    }

    public async Task EnsureRequiredPermissionsAsync()
    {
        if (Volatile.Read(ref _promptFlowCompleted) == Completed)
            return;

        await PromptGate.WaitAsync();
        try
        {
            if (Volatile.Read(ref _promptFlowCompleted) == Completed)
                return;

            try
            {
                await RunPromptFlowAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ScreenPainter Permission Error]: {ex.Message}");
            }
            finally
            {
                // The flow is one shot even when the user declines or a system screen never
                // reports back: otherwise every collection load re-opened the same prompts.
                Volatile.Write(ref _promptFlowCompleted, Completed);
            }
        }
        finally
        {
            PromptGate.Release();
        }
    }

    public Task<bool> IsBatteryOptimizationExemptAsync() => Task.FromResult(IsBatteryOptimizationExempt());

    public async Task<BatteryExemptionResult> RequestBatteryOptimizationExemptionAsync()
    {
#if ANDROID
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(23))
                return new BatteryExemptionResult(BatteryExemptionOutcome.NotRequired);

            var context = global::Android.App.Application.Context;
            var packageName = context.PackageName;
            if (string.IsNullOrEmpty(packageName))
                return new BatteryExemptionResult(BatteryExemptionOutcome.Failed, "The app package could not be determined.");

            var powerManager = (global::Android.OS.PowerManager?)context.GetSystemService(global::Android.Content.Context.PowerService);
            if (powerManager?.IsIgnoringBatteryOptimizations(packageName) == true)
                return new BatteryExemptionResult(BatteryExemptionOutcome.AlreadyExempt);

            if (!StartBatteryOptimizationSettings(context))
                return new BatteryExemptionResult(BatteryExemptionOutcome.Failed, "The battery settings screen could not be opened.");

            // Whether the exemption was granted can only be read once the user is back in the app.
            await WaitForAppResumeAsync();

            return IsBatteryOptimizationExempt()
                ? new BatteryExemptionResult(BatteryExemptionOutcome.Granted)
                : new BatteryExemptionResult(BatteryExemptionOutcome.StillOptimized);
        }
        catch (Exception ex)
        {
            return new BatteryExemptionResult(BatteryExemptionOutcome.Failed, ex.Message);
        }
#else
        await Task.CompletedTask;
        return new BatteryExemptionResult(BatteryExemptionOutcome.NotRequired);
#endif
    }

    private async Task RunPromptFlowAsync()
    {
        await EnsureStorageReadAsync();
        await EnsureAllFilesAccessAsync();
        await EnsureBatteryOptimizationExemptionAsync();
        await EnsureExactAlarmPermissionAsync();
        await EnsureNotificationPermissionAsync();
        await EnsureUsageStatsPermissionAsync();
    }

    private async Task EnsureStorageReadAsync()
    {
        var status = await Permissions.CheckStatusAsync<Permissions.StorageRead>();
        if (status == PermissionStatus.Granted)
            return;

        bool answer = await _dialogs.DisplayAlertAsync(
            "Permissions Required",
            "Screen Painter needs Storage & Media access to scan your picture folders and set wallpapers automatically.",
            "Grant Access",
            "Later");

        if (answer)
            await Permissions.RequestAsync<Permissions.StorageRead>();
    }

    private async Task EnsureAllFilesAccessAsync()
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(30))
            return;

        if (global::Android.OS.Environment.IsExternalStorageManager)
            return;

        // Android 11 replaced the storage grant with a special-access screen. Explain it first, and
        // wait until the app is back in front before continuing: the next prompt used to appear on
        // top of this settings screen, which looked exactly like a prompt firing while the user was
        // away from the app.
        bool answer = await _dialogs.DisplayAlertAsync(
            "All Files Access",
            "Android 11 and later only let Screen Painter read the picture folders you add when All Files Access is allowed. Screen Painter reads those folders only and never uploads anything.",
            "Open Settings",
            "Later");

        if (!answer)
            return;

        if (!StartAllFilesAccessSettings())
            return;

        await WaitForAppResumeAsync();

        if (!global::Android.OS.Environment.IsExternalStorageManager)
            Debug.WriteLine("[Permission] All Files Access is still not granted.");
#else
        await Task.CompletedTask;
#endif
    }

    private async Task EnsureBatteryOptimizationExemptionAsync()
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(23))
            return;

        var context = global::Android.App.Application.Context;
        var packageName = context.PackageName;
        var powerManager = (global::Android.OS.PowerManager?)context.GetSystemService(global::Android.Content.Context.PowerService);
        if (powerManager == null || string.IsNullOrEmpty(packageName))
            return;

        if (powerManager.IsIgnoringBatteryOptimizations(packageName))
            return;

        bool answer = await _dialogs.DisplayAlertAsync(
            "Keep Running in Background",
            "To reliably rotate wallpapers when the app is closed, Screen Painter needs to be exempt from battery optimization. Please allow it on the next screen.",
            "Open Settings",
            "Later");

        if (!answer)
            return;

        if (StartBatteryOptimizationSettings(context))
        {
            await WaitForAppResumeAsync();

            // Re-read after resume: the intent only opens the screen, the user is what grants it.
            if (!powerManager.IsIgnoringBatteryOptimizations(packageName))
                Debug.WriteLine("[Permission] Battery optimization exemption is still not granted.");
        }
#else
        await Task.CompletedTask;
#endif
    }

    private async Task EnsureExactAlarmPermissionAsync()
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
            return;

        var context = global::Android.App.Application.Context;
        var alarmManager = (global::Android.App.AlarmManager?)context.GetSystemService(global::Android.Content.Context.AlarmService);
        if (alarmManager == null || alarmManager.CanScheduleExactAlarms())
            return;

        bool answer = await _dialogs.DisplayAlertAsync(
            "Allow Exact Alarms",
            "Screen Painter uses exact alarms to restart its background wallpaper service if Android stops it. Please allow exact alarms on the next screen.",
            "Open Settings",
            "Later");

        if (!answer)
            return;

        if (StartExactAlarmSettings(context))
        {
            await WaitForAppResumeAsync();

            if (!alarmManager.CanScheduleExactAlarms())
                Debug.WriteLine("[Permission] Exact alarm permission is still not granted.");
        }
#else
        await Task.CompletedTask;
#endif
    }

    private async Task EnsureNotificationPermissionAsync()
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
            return;

        var status = await Permissions.CheckStatusAsync<Permissions.PostNotifications>();
        if (status == PermissionStatus.Granted)
            return;

        bool answer = await _dialogs.DisplayAlertAsync(
            "Allow Notifications",
            "Screen Painter runs its wallpaper rotation from a background service. Android only keeps that service visible while its notification is shown, so without this permission you get no indication that rotation is running. Please allow notifications on the next prompt.",
            "Allow",
            "Later");

        if (!answer)
            return;

        await Permissions.RequestAsync<Permissions.PostNotifications>();
#else
        await Task.CompletedTask;
#endif
    }

    private async Task EnsureUsageStatsPermissionAsync()
    {
#if ANDROID
        if (!OperatingSystem.IsAndroidVersionAtLeast(21))
            return;

        var context = global::Android.App.Application.Context;
        var appOps = (global::Android.App.AppOpsManager?)context.GetSystemService(global::Android.Content.Context.AppOpsService);
        if (appOps == null)
            return;

        var mode = appOps.CheckOpNoThrow(
            global::Android.App.AppOpsManager.OpstrGetUsageStats,
            global::Android.OS.Process.MyUid(),
            context.PackageName ?? string.Empty);

        if (mode == global::Android.App.AppOpsManagerMode.Allowed)
            return;

        bool answer = await _dialogs.DisplayAlertAsync(
            "Usage Access Required",
            "To detect when you return to the home screen for OnVisible wallpaper rotation, Screen Painter needs Usage Access permission. Please enable it on the next screen.",
            "Open Settings",
            "Later");

        if (!answer)
            return;

        if (StartUsageAccessSettings())
        {
            await WaitForAppResumeAsync();

            var modeAfterResume = appOps.CheckOpNoThrow(
                global::Android.App.AppOpsManager.OpstrGetUsageStats,
                global::Android.OS.Process.MyUid(),
                context.PackageName ?? string.Empty);

            if (modeAfterResume != global::Android.App.AppOpsManagerMode.Allowed)
                Debug.WriteLine("[Permission] Usage access is still not granted.");
        }
#else
        await Task.CompletedTask;
#endif
    }

    private static bool IsBatteryOptimizationExempt()
    {
#if ANDROID
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(23))
                return true;

            var context = global::Android.App.Application.Context;
            var packageName = context.PackageName;
            if (string.IsNullOrEmpty(packageName))
                return false;

            var powerManager = (global::Android.OS.PowerManager?)context.GetSystemService(global::Android.Content.Context.PowerService);
            return powerManager?.IsIgnoringBatteryOptimizations(packageName) ?? false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Battery Optimization State Error]: {ex.Message}");
            return false;
        }
#else
        return true;
#endif
    }

    /// <summary>
    /// Completes once the app window is resumed after a system settings screen, so the prompt flow
    /// never advances while Screen Painter is not the app in front.
    /// </summary>
    private static Task WaitForAppResumeAsync()
    {
        var window = Application.Current?.Windows.FirstOrDefault();
        if (window == null)
            return Task.CompletedTask;

        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnResumed(object? sender, EventArgs e)
        {
            window.Resumed -= OnResumed;
            resumed.TrySetResult();
        }

        window.Resumed += OnResumed;
        return resumed.Task;
    }

#if ANDROID
    private static bool StartAllFilesAccessSettings()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(30))
            return false;

        try
        {
            var context = global::Android.App.Application.Context;
            var intent = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionManageAppAllFilesAccessPermission);
            intent.SetData(global::Android.Net.Uri.Parse($"package:{context.PackageName}"));
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[All Files Access Error]: {ex.Message}");
        }

        try
        {
            var context = global::Android.App.Application.Context;
            var intent = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionManageAllFilesAccessPermission);
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[All Files Access Fallback Error]: {ex.Message}");
            return false;
        }
    }

    private static bool StartBatteryOptimizationSettings(global::Android.Content.Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(23))
            return false;

        try
        {
#pragma warning disable CA1416
            var intent = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations);
            intent.SetData(global::Android.Net.Uri.Parse($"package:{context.PackageName}"));
#pragma warning restore CA1416
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Battery Optimization Prompt Error]: {ex.Message}");
        }

        try
        {
            var fallback = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionIgnoreBatteryOptimizationSettings);
            fallback.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(fallback);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Battery Optimization Fallback Error]: {ex.Message}");
            return false;
        }
    }

    private static bool StartExactAlarmSettings(global::Android.Content.Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31))
            return false;

        try
        {
            var intent = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionRequestScheduleExactAlarm);
            intent.SetData(global::Android.Net.Uri.Parse($"package:{context.PackageName}"));
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Exact Alarm Prompt Error]: {ex.Message}");
            return false;
        }
    }

    private static bool StartUsageAccessSettings()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(21))
            return false;

        try
        {
            var intent = new global::Android.Content.Intent(global::Android.Provider.Settings.ActionUsageAccessSettings);
            intent.AddFlags(global::Android.Content.ActivityFlags.NewTask);
            global::Android.App.Application.Context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[UsageStats Permission Error]: {ex.Message}");
            return false;
        }
    }
#endif
}
