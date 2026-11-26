using System.Threading.Tasks;

namespace Screen_Painter.ViewModels;

/// <summary>
/// What happened when the app asked the platform for a battery-optimisation exemption.
/// </summary>
public enum BatteryExemptionOutcome
{
    NotRequired,
    AlreadyExempt,
    Granted,
    StillOptimized,
    Failed
}

/// <summary>Result of <see cref="IPermissionService.RequestBatteryOptimizationExemptionAsync"/>.</summary>
public sealed record BatteryExemptionResult(BatteryExemptionOutcome Outcome, string? ErrorMessage = null);

/// <summary>
/// The device permissions Screen Painter needs for background wallpaper rotation, plus the battery
/// exemption the foreground service depends on. Keeping this behind an interface removes the
/// permission walkthrough and the raw platform intents from the view models, and gives the prompt
/// flow a single owner instead of one flag per transient view-model instance.
/// </summary>
public interface IPermissionService
{
    /// <summary>
    /// Walks the user through the permission prompts the app needs. The walkthrough runs at most
    /// once per app session; later calls only re-check the current state.
    /// </summary>
    Task EnsureRequiredPermissionsAsync();

    /// <summary>True when the platform will not optimise the app's background work away.</summary>
    Task<bool> IsBatteryOptimizationExemptAsync();

    /// <summary>
    /// Asks for the media-read permission only when a legacy absolute-path folder still relies on
    /// the MediaStore fallback. Storage Access Framework folders never call this, and the startup
    /// walkthrough no longer asks for storage at all.
    /// </summary>
    Task EnsureLegacyMediaAccessAsync();

    /// <summary>
    /// Opens the battery-optimisation settings screen, waits for the user to come back, and reports
    /// the state it found. Callers show the message; the service does not talk to the UI beyond the
    /// prompt it needs to make the request.
    /// </summary>
    Task<BatteryExemptionResult> RequestBatteryOptimizationExemptionAsync();
}
