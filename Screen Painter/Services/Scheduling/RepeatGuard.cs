using System;
using System.Collections.Generic;
using Screen_Painter.Services.Cache;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Keeps a picture from coming back too soon: it must clear both the rotation-count window and the
/// time window, because either alone leaves a hole.
/// </summary>
public static class RepeatGuard
{
    /// <summary>A picture with no history is always allowed. History must be newest-first.</summary>
    public static bool CanApply(
        IReadOnlyList<ShownImage> history,
        string? candidateKey,
        int rotationWindow,
        int timeWindowMinutes,
        int poolSize,
        DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(candidateKey) || history == null || history.Count == 0)
            return true;

        // Also capped at the history length: the pool size is often only an estimate.
        int effectiveWindow = Math.Min(
            EffectiveRotationWindow(rotationWindow, poolSize),
            history.Count);

        for (int i = 0; i < history.Count; i++)
        {
            var shown = history[i];
            if (!string.Equals(shown.Key, candidateKey, StringComparison.OrdinalIgnoreCase))
                continue;

            // Newest-first, so the index is the number of rotations since this picture was shown.
            if (i < effectiveWindow)
                return false;

            if (timeWindowMinutes > 0 &&
                nowUtc - shown.AppliedAtUtc < TimeSpan.FromMinutes(timeWindowMinutes))
            {
                return false;
            }

            return true;
        }

        return true;
    }

    /// <summary>
    /// Clamped to poolSize - 1: a window as large as the pool would block every candidate forever.
    /// </summary>
    public static int EffectiveRotationWindow(int rotationWindow, int poolSize)
    {
        if (rotationWindow <= 0 || poolSize <= 1)
            return 0;

        return Math.Min(rotationWindow, poolSize - 1);
    }

    /// <summary>
    /// Fallback when every candidate is too recent: a never-applied picture first, else the one
    /// applied longest ago; ties keep the earlier candidate. Default when there are no candidates.
    /// </summary>
    public static T? PickFallback<T>(
        IReadOnlyList<ShownImage> history,
        IReadOnlyList<T> candidates,
        Func<T, string?> keySelector)
    {
        if (candidates == null || candidates.Count == 0)
            return default;

        T? best = default;
        DateTime? bestLastShown = null;
        bool haveBest = false;

        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var key = keySelector(candidate);

            DateTime? lastShown = null;
            if (!string.IsNullOrEmpty(key) && history != null)
            {
                for (int h = 0; h < history.Count; h++)
                {
                    if (string.Equals(history[h].Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        lastShown = history[h].AppliedAtUtc;
                        break;
                    }
                }
            }

            if (!haveBest)
            {
                best = candidate;
                bestLastShown = lastShown;
                haveBest = true;
                continue;
            }

            if (bestLastShown == null || (lastShown != null && lastShown.Value >= bestLastShown.Value))
                continue;

            best = candidate;
            bestLastShown = lastShown;
        }

        return best;
    }
}
