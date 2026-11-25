using System;

namespace Screen_Painter.Services;

/// <summary>
/// When an update check may hit the network, and what it is allowed to record.
///
/// <para>
/// The automatic check is budgeted at once a day, the manual one at once every five minutes. The
/// defect this exists for: a manual check overwrote the persisted automatic-check stamp, so asking
/// for an update from Settings silently skipped the next launch's check for a full day.
/// </para>
///
/// <para>Pure, so it compile-links into the unit-test assembly.</para>
/// </summary>
public static class UpdateCheckPolicy
{
    /// <summary>Minimum gap between two manual checks.</summary>
    public static readonly TimeSpan ManualCooldown = TimeSpan.FromMinutes(5);

    /// <summary>Minimum gap between two automatic checks.</summary>
    public static readonly TimeSpan AutoCooldown = TimeSpan.FromHours(24);

    /// <summary>True when this call should hit the network.</summary>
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

    /// <summary>
    /// True when this check should refresh the persisted automatic-check stamp. Only an automatic
    /// check spends that budget; a manual check records itself separately.
    /// </summary>
    public static bool ShouldStampAutoCheck(bool bypassCooldown) => !bypassCooldown;
}
