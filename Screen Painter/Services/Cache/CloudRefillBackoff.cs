using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Cache;

/// <summary>
/// Per-collection exponential backoff for failing cloud refills and a quiet cooldown when a small
/// remote library is already completely cached locally. Reset when connectivity returns or the user
/// edits/manually retries a collection.
/// </summary>
public sealed class CloudRefillBackoff
{
    private static readonly TimeSpan[] FailureDelays =
    {
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30)
    };

    private static readonly TimeSpan CatalogExhaustedDelay = TimeSpan.FromMinutes(30);

    private readonly object _lock = new();
    private readonly Dictionary<string, (int ConsecutiveFailures, DateTime RetryAfterUtc)> _state =
        new(StringComparer.OrdinalIgnoreCase);

    public bool CanAttempt(string collectionId, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(collectionId))
            return true;

        lock (_lock)
        {
            return !_state.TryGetValue(collectionId, out var entry) || nowUtc >= entry.RetryAfterUtc;
        }
    }

    public TimeSpan RecordFailure(string collectionId, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(collectionId))
            return TimeSpan.Zero;

        lock (_lock)
        {
            int count = _state.TryGetValue(collectionId, out var prev) ? prev.ConsecutiveFailures + 1 : 1;
            var delay = FailureDelays[Math.Min(count - 1, FailureDelays.Length - 1)];
            _state[collectionId] = (count, nowUtc + delay);
            return delay;
        }
    }

    public void RecordCatalogFullyCached(string collectionId, DateTime nowUtc)
    {
        if (string.IsNullOrEmpty(collectionId))
            return;

        lock (_lock)
        {
            _state[collectionId] = (0, nowUtc + CatalogExhaustedDelay);
        }
    }

    public void RecordSuccess(string collectionId)
    {
        if (string.IsNullOrEmpty(collectionId))
            return;

        lock (_lock)
        {
            _state.Remove(collectionId);
        }
    }

    public void Reset(string collectionId) => RecordSuccess(collectionId);

    public void ResetAll()
    {
        lock (_lock)
        {
            _state.Clear();
        }
    }
}
