using System.Threading.Tasks;

namespace Screen_Painter.ViewModels;

public enum BatteryExemptionOutcome
{
    NotRequired,
    AlreadyExempt,
    Granted,
    StillOptimized,
    Failed
}

public sealed record BatteryExemptionResult(BatteryExemptionOutcome Outcome, string? ErrorMessage = null);

/// <summary>
/// Device permissions and the battery exemption that background wallpaper rotation depends on,
/// owned in one place so transient view models don't each re-run the prompts.
/// </summary>
public interface IPermissionService
{
    /// <summary>Runs the permission walkthrough at most once per app session.</summary>
    Task EnsureRequiredPermissionsAsync();

    Task<bool> IsBatteryOptimizationExemptAsync();

    /// <summary>
    /// Only for legacy absolute-path folders that fall back to MediaStore; SAF folders need no
    /// storage permission.
    /// </summary>
    Task EnsureLegacyMediaAccessAsync();

    /// <summary>
    /// Opens the battery settings screen, waits for the user to return, then reports the resulting
    /// state; the caller is responsible for telling the user.
    /// </summary>
    Task<BatteryExemptionResult> RequestBatteryOptimizationExemptionAsync();
}
