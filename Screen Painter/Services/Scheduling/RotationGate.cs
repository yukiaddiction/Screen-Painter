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
    private readonly record struct GateEntry(DateTime? CommittedUtc, DateTime? ClaimedUtc)
    {
        public DateTime? EffectiveLastUtc =>
            CommittedUtc.HasValue && ClaimedUtc.HasValue
                ? (CommittedUtc.Value >= ClaimedUtc.Value ? CommittedUtc : ClaimedUtc)
                : (CommittedUtc ?? ClaimedUtc);
    }

    private readonly ConcurrentDictionary<string, GateEntry> _entries = new(StringComparer.Ordinal);
    private readonly IRotationStore? _store;

    public RotationGate(IRotationStore? store = null)
    {
        _store = store;
    }

    public int Count => _entries.Count;

    /// <summary>
    /// Falls back to the store on a miss, so a restarted service resumes its cadence instead of
    /// rotating immediately because memory is empty. For per-surface keys, falls back once to the
    /// legacy un-suffixed collection key if no surface key was persisted yet.
    /// </summary>
    private bool TryGetCommittedCore(string key, out DateTime last)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.CommittedUtc.HasValue)
        {
            last = entry.CommittedUtc.Value;
            return true;
        }

        var stored = _store?.Get(key);
        if (!stored.HasValue)
        {
            var baseId = RotationGateKeys.ExtractCollectionId(key);
            if (!string.Equals(baseId, key, StringComparison.Ordinal))
                stored = _store?.Get(baseId);
        }

        if (stored.HasValue)
        {
            var storedUtc = stored.Value;
            _entries.AddOrUpdate(
                key,
                _ => new GateEntry(CommittedUtc: storedUtc, ClaimedUtc: null),
                (_, existing) => existing.CommittedUtc.HasValue
                    ? existing
                    : new GateEntry(CommittedUtc: storedUtc, ClaimedUtc: existing.ClaimedUtc));
            last = storedUtc;
            return true;
        }

        last = default;
        return false;
    }

    /// <summary>
    /// Atomically claims the rotation; true only for the winner. The claim lives in memory only
    /// until <see cref="CommitRotation"/> or <see cref="ReleaseClaim"/>.
    /// </summary>
    public bool TryBeginRotation(string collectionId, double cooldownSeconds, DateTime nowUtc)
    {
        TryGetCommittedCore(collectionId, out _);

        while (true)
        {
            if (_entries.TryGetValue(collectionId, out var current))
            {
                var last = current.EffectiveLastUtc;
                if (last.HasValue && (nowUtc - last.Value).TotalSeconds < cooldownSeconds)
                    return false;

                var claimed = new GateEntry(current.CommittedUtc, ClaimedUtc: nowUtc);
                if (_entries.TryUpdate(collectionId, claimed, current))
                    return true;
            }
            else if (_entries.TryAdd(collectionId, new GateEntry(CommittedUtc: null, ClaimedUtc: nowUtc)))
            {
                return true;
            }
            // Lost a race with another thread; retry with a fresh snapshot.
        }
    }

    /// <summary>Only applied rotations are persisted, so a failed claim can't survive a restart as "recently rotated".</summary>
    public void CommitRotation(string collectionId, DateTime nowUtc)
    {
        _entries[collectionId] = new GateEntry(CommittedUtc: nowUtc, ClaimedUtc: null);
        _store?.Set(collectionId, nowUtc);
    }

    /// <summary>
    /// Drops an uncommitted claim without erasing any previously committed timestamp, so a failed
    /// attempt allows an immediate retry while keeping prior cadence history intact.
    /// </summary>
    public void ReleaseClaim(string collectionId)
    {
        while (_entries.TryGetValue(collectionId, out var current))
        {
            if (current.CommittedUtc.HasValue)
            {
                var restored = new GateEntry(current.CommittedUtc, ClaimedUtc: null);
                if (_entries.TryUpdate(collectionId, restored, current))
                    return;
            }
            else if (_entries.TryRemove(new KeyValuePair<string, GateEntry>(collectionId, current)))
            {
                return;
            }
        }
    }

    public DateTime? GetLastCommittedUtc(string key)
        => TryGetCommittedCore(key, out var last) ? last : null;

    public bool ShouldRotateTimerCollection(WallpaperCollection collection, DateTime nowUtc)
    {
        DateTime? last = TryGetCommittedCore(collection.Id, out var lastTime) ? lastTime : null;
        return SchedulePolicy.ShouldRotateTimer(last, collection.TimerIntervalMinutes, nowUtc);
    }

    public bool ShouldRotateTimerSurface(WallpaperCollection collection, TargetScreen surface, DateTime nowUtc)
    {
        var key = RotationGateKeys.ForSurface(collection.Id, surface);
        DateTime? last = TryGetCommittedCore(key, out var lastTime) ? lastTime : null;
        return SchedulePolicy.ShouldRotateTimer(last, collection.TimerIntervalMinutes, nowUtc);
    }

    public bool TryGetLastRotated(string collectionId, out DateTime lastRotated)
    {
        if (_entries.TryGetValue(collectionId, out var entry) && entry.EffectiveLastUtc.HasValue)
        {
            lastRotated = entry.EffectiveLastUtc.Value;
            return true;
        }

        lastRotated = default;
        return false;
    }

    /// <summary>Drops deleted collections (including per-surface keys) so the gate stays bounded in a 24/7 service.</summary>
    public void PruneToValidIds(IEnumerable<string> validIds)
    {
        var valid = new HashSet<string>(validIds, StringComparer.OrdinalIgnoreCase);
        foreach (var key in _entries.Keys)
        {
            if (!valid.Contains(key) && !valid.Contains(RotationGateKeys.ExtractCollectionId(key)))
            {
                _entries.TryRemove(key, out _);
                _store?.Remove(key);
            }
        }
    }
}
