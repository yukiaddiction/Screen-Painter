using System.Collections.Generic;
using System.Linq;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Scheduling;

public sealed record ResolvedRotationAssignment(WallpaperCollection Collection, TargetScreen EffectiveTarget);

/// <summary>
/// Resolves non-overlapping Home and Lock assignments for a trigger. Dedicated single-screen
/// collections take priority on their surface over <see cref="TargetScreen.Both"/> collections so
/// separate Home and Lock configurations never overwrite each other.
/// </summary>
public static class TargetResolutionPolicy
{
    public static IReadOnlyList<ResolvedRotationAssignment> Resolve(
        IEnumerable<WallpaperCollection> eligibleCollections,
        TargetScreen surfaceScope = TargetScreen.Both)
    {
        var list = eligibleCollections.ToList();
        WallpaperCollection? homeWinner = null;
        WallpaperCollection? lockWinner = null;

        if (surfaceScope is TargetScreen.Home or TargetScreen.Both)
        {
            homeWinner = list.FirstOrDefault(c => c.Target == TargetScreen.Home)
                      ?? list.FirstOrDefault(c => c.Target == TargetScreen.Both);
        }

        if (surfaceScope is TargetScreen.Lock or TargetScreen.Both)
        {
            lockWinner = list.FirstOrDefault(c => c.Target == TargetScreen.Lock)
                      ?? list.FirstOrDefault(c => c.Target == TargetScreen.Both);
        }

        var result = new List<ResolvedRotationAssignment>(2);
        if (homeWinner != null && ReferenceEquals(homeWinner, lockWinner))
        {
            result.Add(new ResolvedRotationAssignment(homeWinner, TargetScreen.Both));
            return result;
        }

        if (homeWinner != null)
            result.Add(new ResolvedRotationAssignment(homeWinner, TargetScreen.Home));
        if (lockWinner != null)
            result.Add(new ResolvedRotationAssignment(lockWinner, TargetScreen.Lock));

        return result;
    }
}
