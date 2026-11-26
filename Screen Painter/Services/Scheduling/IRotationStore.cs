using System;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Persistence for the rotation gate, so a service restart does not look like "never rotated".
/// Deliberately lookup-only: the gate asks for one collection at a time.
/// </summary>
public interface IRotationStore
{
    /// <summary>The stored UTC timestamp for <paramref name="key"/>, or null when absent.</summary>
    DateTime? Get(string key);

    /// <summary>Stores the UTC timestamp for <paramref name="key"/>.</summary>
    void Set(string key, DateTime utc);

    /// <summary>Drops the entry for <paramref name="key"/>.</summary>
    void Remove(string key);
}
