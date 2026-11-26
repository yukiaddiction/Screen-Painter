using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Guarantees one rotation per collection per cooldown even when timer and screen-wake triggers fire
/// together. Time is injected (UTC) so it is unit-testable.
/// </summary>
public class RotationGate
{
    private readonly ConcurrentDictionary<string, DateTime> _lastRotated = new();
    private readonly IRotationStore? _store;

    public RotationGate(IRotationStore? store = null)
    {
        _store = store;
    }

    public int Count => _lastRotated.Count;

    /// <summary>
    /// Falls back to the store on a miss, so a restarted service resumes its cadence instead of
    /// rotating immediately because memory is empty.
    /// </summary>
    private bool TryGetLastRotatedCore(string collectionId, out DateTime last)
    {
        if (_lastRotated.TryGetValue(collectionId, out last))
            return true;

        var stored = _store?.Get(collectionId);
        if (stored.HasValue)
        {
            _lastRotated[collectionId] = stored.Value;
            last = stored.Value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Atomically claims the rotation; true only for the winner. The claim lives in memory only
    /// until <see cref="CommitRotation"/> or <see cref="ReleaseClaim"/>.
    /// </summary>
    public bool TryBeginRotation(string collectionId, double cooldownSeconds, DateTime nowUtc)
    {
        TryGetLastRotatedCore(collectionId, out _);

        while (true)
        {
            if (_lastRotated.TryGetValue(collectionId, out var last))
            {
                if ((nowUtc - last).TotalSeconds < cooldownSeconds)
                    return false;

                if (_lastRotated.TryUpdate(collectionId, nowUtc, last))
                    return true;
            }
            else if (_lastRotated.TryAdd(collectionId, nowUtc))
            {
                return true;
            }
            // Lost a race with another thread; retry with a fresh snapshot.
        }
    }

    /// <summary>Only applied rotations are persisted, so a failed claim can't survive a restart as "recently rotated".</summary>
    public void CommitRotation(string collectionId, DateTime nowUtc)
    {
        _lastRotated[collectionId] = nowUtc;
        _store?.Set(collectionId, nowUtc);
    }

    /// <summary>Drops a failed claim so the next trigger can retry instead of waiting out a window that produced no wallpaper.</summary>
    public void ReleaseClaim(string collectionId)
    {
        _lastRotated.TryRemove(collectionId, out _);
        _store?.Remove(collectionId);
    }

    public bool ShouldRotateTimerCollection(WallpaperCollection collection, DateTime nowUtc)
    {
        DateTime? last = TryGetLastRotatedCore(collection.Id, out var lastTime) ? lastTime : null;
        return SchedulePolicy.ShouldRotateTimer(last, collection.TimerIntervalMinutes, nowUtc);
    }

    public bool TryGetLastRotated(string collectionId, out DateTime lastRotated)
        => _lastRotated.TryGetValue(collectionId, out lastRotated);

    /// <summary>Drops deleted collections so the gate stays bounded in a 24/7 service.</summary>
    public void PruneToValidIds(IEnumerable<string> validIds)
    {
        var valid = new HashSet<string>(validIds, StringComparer.OrdinalIgnoreCase);
        foreach (var key in _lastRotated.Keys)
        {
            if (!valid.Contains(key))
            {
                _lastRotated.TryRemove(key, out _);
                _store?.Remove(key);
            }
        }
    }
}
