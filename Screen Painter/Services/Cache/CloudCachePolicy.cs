using System;
using System.Collections.Generic;
using System.Linq;
using Screen_Painter.Services.Scheduling;

namespace Screen_Painter.Services.Cache;

public sealed record CachedFileEntry(
    string FilePath,
    string Key,
    DateTime WrittenUtc,
    long SizeBytes = 0,
    string CollectionId = "");

public sealed record CacheSelectionResult(CachedFileEntry Selected, bool UsedFallback);

/// <summary>
/// Pure selection, watermark, retention, and size-eviction rules for the rolling cloud cache.
/// Kept MAUI-free so every offline and batching edge case is directly unit-tested.
/// </summary>
public static class CloudCachePolicy
{
    public static Dictionary<string, DateTime> BuildLastShownMap(IReadOnlyList<ShownImage>? history)
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        if (history == null)
            return map;

        for (int i = 0; i < history.Count; i++)
        {
            var item = history[i];
            if (string.IsNullOrEmpty(item.Key))
                continue;

            if (!map.TryGetValue(item.Key, out var existing) || item.AppliedAtUtc > existing)
                map[item.Key] = item.AppliedAtUtc;
        }

        return map;
    }

    /// <summary>
    /// A cached file is consumed once it has been applied after it was written to disk.
    /// Re-downloading an older picture later produces a newer WrittenUtc, making it fresh again.
    /// </summary>
    public static bool IsConsumed(CachedFileEntry entry, IReadOnlyDictionary<string, DateTime> lastShownByKey)
        => !string.IsNullOrEmpty(entry.Key)
           && lastShownByKey.TryGetValue(entry.Key, out var appliedAtUtc)
           && appliedAtUtc >= entry.WrittenUtc;

    public static int CountFresh(IReadOnlyList<CachedFileEntry> files, IReadOnlyList<ShownImage>? history)
    {
        if (files == null || files.Count == 0)
            return 0;

        var lastShown = BuildLastShownMap(history);
        int fresh = 0;
        for (int i = 0; i < files.Count; i++)
        {
            if (!IsConsumed(files[i], lastShown))
                fresh++;
        }

        return fresh;
    }

    public static bool ShouldTriggerRefill(int totalCount, int freshCount, int targetCount, int lowWatermark)
    {
        int clampedTarget = Math.Max(1, targetCount);
        int clampedWatermark = Math.Clamp(lowWatermark, 0, Math.Max(0, clampedTarget - 1));
        return totalCount < clampedTarget || freshCount <= clampedWatermark;
    }

    public static int ComputeDownloadBudget(int freshCount, int targetCount)
        => Math.Max(0, Math.Max(1, targetCount) - Math.Max(0, freshCount));

    public static List<string> FilterUncachedCandidates(
        IReadOnlyList<string> identifiers,
        ISet<string> cachedKeys,
        Func<string, string> keySelector)
    {
        var uncached = new List<string>();
        if (identifiers == null || identifiers.Count == 0)
            return uncached;

        for (int i = 0; i < identifiers.Count; i++)
        {
            var id = identifiers[i];
            if (string.IsNullOrEmpty(id))
                continue;

            var key = keySelector(id);
            if (!string.IsNullOrEmpty(key) && !cachedKeys.Contains(key))
                uncached.Add(id);
        }

        return uncached;
    }

    /// <summary>
    /// Prefers fresh (unshown) cached pictures that clear the repeat window; when offline and only
    /// consumed pictures remain, cycles least-recently-shown across the full retained pool so
    /// rotation stays seamless without getting stuck on one picture.
    /// </summary>
    public static CacheSelectionResult? SelectCandidate(
        IReadOnlyList<CachedFileEntry> files,
        IReadOnlyList<ShownImage> history,
        bool avoidRecentRepeats,
        int rotationWindow,
        int timeWindowMinutes,
        int poolSize,
        DateTime nowUtc)
    {
        if (files == null || files.Count == 0)
            return null;

        var ordered = files
            .OrderBy(f => f.WrittenUtc)
            .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lastShown = BuildLastShownMap(history);
        var fresh = new List<CachedFileEntry>(ordered.Count);
        var consumed = new List<CachedFileEntry>(ordered.Count);

        for (int i = 0; i < ordered.Count; i++)
        {
            if (IsConsumed(ordered[i], lastShown))
                consumed.Add(ordered[i]);
            else
                fresh.Add(ordered[i]);
        }

        if (fresh.Count > 0)
        {
            if (!avoidRecentRepeats || history == null || history.Count == 0)
                return new CacheSelectionResult(fresh[0], UsedFallback: false);

            for (int i = 0; i < fresh.Count; i++)
            {
                if (RepeatGuard.CanApply(history, fresh[i].Key, rotationWindow, timeWindowMinutes, poolSize, nowUtc))
                    return new CacheSelectionResult(fresh[i], UsedFallback: false);
            }

            var freshFallback = RepeatGuard.PickFallback(history, fresh, f => f.Key) ?? fresh[0];
            return new CacheSelectionResult(freshFallback, UsedFallback: true);
        }

        var consumedPick = RepeatGuard.PickFallback(history, consumed, f => f.Key) ?? consumed[0];
        bool allowed = !avoidRecentRepeats ||
            RepeatGuard.CanApply(history, consumedPick.Key, rotationWindow, timeWindowMinutes, Math.Max(consumed.Count, 1), nowUtc);
        return new CacheSelectionResult(consumedPick, UsedFallback: !allowed);
    }

    /// <summary>
    /// Returns already-shown files eligible for deletion only when the collection holds more files
    /// than its retention target (i.e. after fresh replacements succeeded). Never deletes fresh files
    /// and never drops below the retention floor.
    /// </summary>
    public static List<CachedFileEntry> SelectConsumedFilesToPrune(
        IReadOnlyList<CachedFileEntry> files,
        IReadOnlyList<ShownImage> history,
        int targetCount,
        int minRetainedCount)
    {
        if (files == null || files.Count == 0)
            return new List<CachedFileEntry>();

        int floor = Math.Max(Math.Max(1, targetCount), Math.Max(1, minRetainedCount));
        int excess = files.Count - floor;
        if (excess <= 0)
            return new List<CachedFileEntry>();

        var lastShown = BuildLastShownMap(history);
        return files
            .Where(f => IsConsumed(f, lastShown))
            .OrderBy(f => lastShown[f.Key])
            .ThenBy(f => f.WrittenUtc)
            .Take(excess)
            .ToList();
    }

    /// <summary>
    /// Evicts oldest files across collections to fit within <paramref name="maxSizeBytes"/> while
    /// protecting each collection's offline reserve floor first. Falls back to evicting past the
    /// floor only if the floor itself exceeds the total byte cap.
    /// </summary>
    public static List<CachedFileEntry> SelectFilesToEvictForSizeLimit(
        IReadOnlyList<CachedFileEntry> allFiles,
        long maxSizeBytes,
        int minRetainedPerCollection)
    {
        var evictions = new List<CachedFileEntry>();
        if (allFiles == null || allFiles.Count == 0 || maxSizeBytes <= 0)
            return evictions;

        long totalBytes = 0;
        var countsByCollection = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < allFiles.Count; i++)
        {
            var file = allFiles[i];
            totalBytes += Math.Max(0, file.SizeBytes);
            var colKey = file.CollectionId ?? string.Empty;
            countsByCollection[colKey] = countsByCollection.TryGetValue(colKey, out var c) ? c + 1 : 1;
        }

        if (totalBytes <= maxSizeBytes)
            return evictions;

        var ordered = allFiles
            .OrderBy(f => f.WrittenUtc)
            .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        int floor = Math.Max(0, minRetainedPerCollection);
        var evictedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pass 1: evict only above each collection's offline reserve floor.
        for (int i = 0; i < ordered.Count && totalBytes > maxSizeBytes; i++)
        {
            var file = ordered[i];
            var colKey = file.CollectionId ?? string.Empty;
            if (countsByCollection[colKey] <= floor)
                continue;

            countsByCollection[colKey]--;
            totalBytes -= Math.Max(0, file.SizeBytes);
            evictions.Add(file);
            evictedSet.Add(file.FilePath);
        }

        // Pass 2: if still over limit, trim remaining oldest files while keeping at least 1 if possible.
        for (int i = 0; i < ordered.Count && totalBytes > maxSizeBytes; i++)
        {
            var file = ordered[i];
            if (evictedSet.Contains(file.FilePath))
                continue;

            var colKey = file.CollectionId ?? string.Empty;
            if (countsByCollection[colKey] <= 1)
                continue;

            countsByCollection[colKey]--;
            totalBytes -= Math.Max(0, file.SizeBytes);
            evictions.Add(file);
            evictedSet.Add(file.FilePath);
        }

        // Pass 3: extreme cap breach — evict any remaining oldest files until under limit.
        for (int i = 0; i < ordered.Count && totalBytes > maxSizeBytes; i++)
        {
            var file = ordered[i];
            if (evictedSet.Contains(file.FilePath))
                continue;

            totalBytes -= Math.Max(0, file.SizeBytes);
            evictions.Add(file);
            evictedSet.Add(file.FilePath);
        }

        return evictions;
    }
}
