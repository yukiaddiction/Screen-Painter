using System;

namespace Screen_Painter.Services.Scheduling;

/// <summary>Persists the rotation gate's UTC timestamps so a service restart doesn't look like "never rotated".</summary>
public interface IRotationStore
{
    DateTime? Get(string key);

    void Set(string key, DateTime utc);

    void Remove(string key);
}
