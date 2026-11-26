using System;

namespace Screen_Painter.Services;

/// <summary>
/// Separate budgets for automatic (daily) and manual (5 min) update checks. Kept apart because a
/// manual check used to overwrite the auto stamp and silently skip the next launch's check for a day.
/// </summary>
public static class UpdateCheckPolicy
{
    public static readonly TimeSpan ManualCooldown = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan AutoCooldown = TimeSpan.FromHours(24);

    public static bool ShouldCheck(
        bool bypassCooldown,
        DateTime nowUtc,
        DateTime lastAutoCheckUtc,
        DateTime lastManualCheckUtc)
    {
        return bypassCooldown
            ? nowUtc - lastManualCheckUtc >= ManualCooldown
            : nowUtc - lastAutoCheckUtc >= AutoCooldown;
    }

    /// <summary>Only an automatic check spends the persisted auto-check budget; manual checks are tracked separately.</summary>
    public static bool ShouldStampAutoCheck(bool bypassCooldown) => !bypassCooldown;
}
