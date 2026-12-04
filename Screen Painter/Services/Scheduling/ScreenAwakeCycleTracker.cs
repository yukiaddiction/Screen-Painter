using System;
using System.Collections.Generic;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Tracks which surface keys already rotated during the current screen-off sleep cycle, so unlock
/// fail-safe only runs when ScreenOff was missed or failed—never double-rotating after long sleep.
/// </summary>
public sealed class ScreenAwakeCycleTracker
{
    private readonly object _lock = new();
    private readonly HashSet<string> _rotatedInCurrentCycle = new(StringComparer.OrdinalIgnoreCase);

    public void BeginSleepCycle()
    {
        lock (_lock)
        {
            _rotatedInCurrentCycle.Clear();
        }
    }

    public void RecordScreenOffRotation(string gateKey)
    {
        if (string.IsNullOrEmpty(gateKey))
            return;

        lock (_lock)
        {
            _rotatedInCurrentCycle.Add(gateKey);
        }
    }

    public bool NeedsUnlockFailSafe(string gateKey)
    {
        if (string.IsNullOrEmpty(gateKey))
            return false;

        lock (_lock)
        {
            return !_rotatedInCurrentCycle.Contains(gateKey);
        }
    }

    public void CompleteUnlockCycle()
    {
        lock (_lock)
        {
            _rotatedInCurrentCycle.Clear();
        }
    }

    public void Prune(IEnumerable<string> validCollectionIds)
    {
        var valid = new HashSet<string>(validCollectionIds, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            _rotatedInCurrentCycle.RemoveWhere(k =>
                !valid.Contains(k) && !valid.Contains(RotationGateKeys.ExtractCollectionId(k)));
        }
    }
}
