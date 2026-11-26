using System;
using System.Globalization;
using Microsoft.Maui.Storage;
using Screen_Painter.Services.Scheduling;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Persists last-rotation times so cadence survives service restarts and app updates. Every call
/// swallows faults: a preferences error must never stop the service starting; a bad entry means "never rotated".
/// </summary>
public sealed class PreferencesRotationStore : IRotationStore
{
    private const string Prefix = "RotationGate.LastRotated.";

    public DateTime? Get(string key)
    {
        try
        {
            var stored = Preferences.Default.Get(Prefix + key, string.Empty);
            if (string.IsNullOrEmpty(stored))
                return null;

            return DateTime.TryParse(
                stored,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed)
                ? parsed.ToUniversalTime()
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Set(string key, DateTime utc)
    {
        try
        {
            Preferences.Default.Set(Prefix + key, utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception)
        {
            // Worst case the next start rotates once early.
        }
    }

    public void Remove(string key)
    {
        try
        {
            Preferences.Default.Remove(Prefix + key);
        }
        catch (Exception)
        {
        }
    }
}
