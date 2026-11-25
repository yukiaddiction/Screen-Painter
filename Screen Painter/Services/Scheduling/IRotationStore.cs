using System;

namespace Screen_Painter.Services.Scheduling;

/// <summary>
/// Persistence for the rotation gate, so a service restart does not look like "never rotated".
///
/// <para>
/// The gate used to be memory-only: a foreground service restarted by Android forgot when it last
/// rotated, so the first trigger after every restart rotated immediately regardless of the
/// collection's interval. It also forgot on every app update.
/// </para>
///
/// <para>
/// Deliberately lookup-only (no enumeration): the gate asks for one collection at a time, which is
/// all the platform preference stores can answer cheaply, and a stale entry for a deleted
/// collection is inert.
/// </para>
///
/// <para>Pure interface, so the gate stays unit-testable with a fake store.</para>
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
