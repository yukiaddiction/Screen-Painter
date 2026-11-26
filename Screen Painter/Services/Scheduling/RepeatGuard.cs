using System;
using System.Collections.Generic;
using Screen_Painter.Services.Cache;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// The rule that keeps a wallpaper from coming back too soon: a picture must clear both the rotation
/// window and the time window, because either one alone leaves a hole.
/// </summary>
public static class RepeatGuard
{
    /// <summary>
    /// Whether <paramref name="candidateKey"/> may be applied now. A picture with no history is
    /// always allowed, and the rotation window is clamped to one less than the pool so a pool too
    /// small to satisfy the window can still rotate.
    /// </summary>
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

        // The window is clamped to the pool, but the pool is often only an estimate: never claim a
        // picture is far enough back than the history can actually prove.
        int effectiveWindow = Math.Min(
            EffectiveRotationWindow(rotationWindow, poolSize),
            history.Count);

        for (int i = 0; i < history.Count; i++)
        {
            var shown = history[i];
            if (!string.Equals(shown.Key, candidateKey, StringComparison.OrdinalIgnoreCase))
                continue;

            // The list is newest-first, so the distance from the front is exactly how many
            // rotations have happened since this picture was on screen.
            if (i < effectiveWindow)
                return false;

            if (timeWindowMinutes > 0 &&
                nowUtc - shown.AppliedAtUtc < TimeSpan.FromMinutes(timeWindowMinutes))
            {
                return false;
            }

            // Only the most recent sighting of this picture is relevant; the list is ordered.
            return true;
        }

        return true;
    }

    /// <summary>
    /// The largest rotation window a pool of <paramref name="poolSize"/> can honour: one less than
    /// the pool, because with a window as large as the pool every candidate is always blocked and
    /// the wallpaper could never change again.
    /// </summary>
    public static int EffectiveRotationWindow(int rotationWindow, int poolSize)
    {
        if (rotationWindow <= 0 || poolSize <= 1)
            return 0;

        return Math.Min(rotationWindow, poolSize - 1);
    }

    /// <summary>
    /// The picture to fall back to when every candidate is still too recent: the one that has been
    /// waiting longest, or a picture that has never been applied.
    /// </summary>
    /// <returns>The chosen candidate, or <c>null</c> when the list is empty.</returns>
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

            // A picture that has never been applied wins outright, then strictly older wins. When
            // neither has been applied they are tied and the earlier candidate keeps its place.
            if (bestLastShown == null || (lastShown != null && lastShown.Value >= bestLastShown.Value))
                continue;

            best = candidate;
            bestLastShown = lastShown;
        }

        return best;
    }
}
