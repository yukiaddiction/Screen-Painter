using System;
using System.Globalization;
using Microsoft.Maui.Storage;
using Screen_Painter.Services.Scheduling;

namespace Screen_Painter.Platforms.Android;

/// <summary>
/// Keeps the rotation gate's last-rotation timestamps in Android preferences, so the foreground
/// service resumes the collection's cadence after a restart or an app update.
///
/// <para>
/// Every call is defensive: the store is constructed during service start-up, and a preferences
/// fault must never stop the service from starting. A missing or unreadable entry simply means
/// "never rotated", which is the old behaviour.
/// </para>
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
            // Losing the persisted cadence only means the next start may rotate once early.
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
