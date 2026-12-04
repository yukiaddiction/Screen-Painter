using System;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Builds per-surface keys for <see cref="RotationGate"/> so Lock and Home surfaces track cadence
/// and cooldown independently even when driven by a single <see cref="TargetScreen.Both"/> collection.
/// </summary>
public static class RotationGateKeys
{
    private const string HomeSuffix = ":Home";
    private const string LockSuffix = ":Lock";

    public static string ForSurface(string collectionId, TargetScreen surface) => surface switch
    {
        TargetScreen.Home => collectionId + HomeSuffix,
        TargetScreen.Lock => collectionId + LockSuffix,
        _ => collectionId
    };

    public static string ExtractCollectionId(string key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        if (key.EndsWith(HomeSuffix, StringComparison.OrdinalIgnoreCase))
            return key[..^HomeSuffix.Length];

        if (key.EndsWith(LockSuffix, StringComparison.OrdinalIgnoreCase))
            return key[..^LockSuffix.Length];

        return key;
    }
}
