using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Platform-agnostic gate that guarantees a single logical rotation per collection
/// within a cooldown window, even when multiple triggers (timer + screen wake) fire
/// simultaneously from different threads. Time is injected so the logic is deterministic
/// and unit-testable.
///
/// <para>
/// Timestamps are UTC. The callers used to pass <c>DateTime.Now</c>, so a clock change or a
/// daylight-saving jump could either suppress rotation for an hour or let it fire twice.
/// </para>
///
/// <para>
/// When an <see cref="IRotationStore"/> is supplied, the gate starts from whatever was last
/// committed, so a restarted service does not treat a collection as never rotated.
/// </para>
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
    /// Last rotation for a collection, from memory or from the store. Reading through the store on
    /// a miss is what makes a restarted service resume the previous cadence instead of rotating
    /// immediately because its dictionary was empty.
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
    /// Atomically claims a rotation window for the given collection. Returns true only if
    /// the caller wins the claim (i.e. no other thread rotated it within the cooldown).
    /// Uses ConcurrentDictionary CAS primitives so simultaneous timer + screen-wake events
    /// cannot both rotate the same collection.
    /// </summary>
    public bool TryBeginRotation(string collectionId, double cooldownSeconds, DateTime nowUtc)
    {
        // Seed from the store first, so the cooldown survives a restart.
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
            // Lost the race against another thread — retry with a fresh snapshot.
        }
    }

    /// <summary>
    /// Records a claim that actually resulted in an applied wallpaper. Only this is persisted:
    /// a claim that failed to apply must not survive a restart as "recently rotated".
    /// </summary>
    public void CommitRotation(string collectionId, DateTime nowUtc)
    {
        _lastRotated[collectionId] = nowUtc;
        _store?.Set(collectionId, nowUtc);
    }

    /// <summary>
    /// Drops a claim whose apply failed, so the next trigger may try again once the cooldown
    /// allows instead of waiting for a window that never produced a wallpaper.
    /// </summary>
    public void ReleaseClaim(string collectionId)
    {
        _lastRotated.TryRemove(collectionId, out _);
        _store?.Remove(collectionId);
    }

    /// <summary>
    /// Returns true when the collection's timer interval has elapsed since the last rotation
    /// (or it has never rotated).
    /// </summary>
    public bool ShouldRotateTimerCollection(WallpaperCollection collection, DateTime nowUtc)
    {
        DateTime? last = TryGetLastRotatedCore(collection.Id, out var lastTime) ? lastTime : null;
        return SchedulePolicy.ShouldRotateTimer(last, collection.TimerIntervalMinutes, nowUtc);
    }

    public void MarkRotated(string collectionId, DateTime nowUtc) => CommitRotation(collectionId, nowUtc);

    public bool TryGetLastRotated(string collectionId, out DateTime lastRotated)
        => _lastRotated.TryGetValue(collectionId, out lastRotated);

    /// <summary>
    /// Removes gate entries for collections that no longer exist (deleted), keeping
    /// the internal dictionary bounded over the lifetime of a 24/7 service.
    /// </summary>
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
