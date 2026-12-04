using System;
using System.Collections.Generic;
using Screen_Painter.Models;

namespace Screen_Painter.Services.Scheduling;

public readonly record struct VisibilityTransition(OnVisibleMode HomeAction, OnVisibleMode LockAction);

/// <summary>
/// Tracks Home and Lock wallpaper visibility independently across screen power, keyguard, home-key,
/// and foreground-package transitions, ignoring transient system overlays.
/// </summary>
public sealed class VisibilityTriggerTracker
{
    private static readonly HashSet<string> TransientSystemPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "android",
        "com.android.systemui",
        "com.android.permissioncontroller",
        "com.google.android.permissioncontroller",
        "com.android.packageinstaller"
    };

    private readonly object _lock = new();
    private bool _screenOn;
    private bool _keyguardLocked;
    private bool? _isLauncherForeground;
    private bool _homeVisible;
    private bool _lockVisible;

    public bool IsScreenOn { get { lock (_lock) return _screenOn; } }
    public bool IsKeyguardLocked { get { lock (_lock) return _keyguardLocked; } }
    public bool IsHomeVisible { get { lock (_lock) return _homeVisible; } }
    public bool IsLockVisible { get { lock (_lock) return _lockVisible; } }

    public static bool IsTransientPackage(string? packageName)
        => string.IsNullOrEmpty(packageName) || TransientSystemPackages.Contains(packageName);

    public void Initialize(bool screenOn, bool keyguardLocked, bool? isLauncherForeground)
    {
        lock (_lock)
        {
            _screenOn = screenOn;
            _keyguardLocked = keyguardLocked;
            _isLauncherForeground = isLauncherForeground;
            _lockVisible = screenOn && keyguardLocked;
            _homeVisible = screenOn && !keyguardLocked && isLauncherForeground == true;
        }
    }

    public VisibilityTransition OnScreenOff()
    {
        lock (_lock)
        {
            _screenOn = false;
            return RecomputeLocked();
        }
    }

    public VisibilityTransition OnScreenOn(bool keyguardLocked)
    {
        lock (_lock)
        {
            _screenOn = true;
            _keyguardLocked = keyguardLocked;
            return RecomputeLocked();
        }
    }

    public VisibilityTransition OnUserPresent(bool? isLauncherForegroundNow)
    {
        lock (_lock)
        {
            _screenOn = true;
            _keyguardLocked = false;
            if (isLauncherForegroundNow.HasValue)
                _isLauncherForeground = isLauncherForegroundNow.Value;
            return RecomputeLocked();
        }
    }

    public VisibilityTransition OnForegroundPackage(string? packageName, IReadOnlySet<string> launcherPackages)
    {
        lock (_lock)
        {
            if (!_screenOn || _keyguardLocked || IsTransientPackage(packageName))
                return new VisibilityTransition(OnVisibleMode.None, OnVisibleMode.None);

            _isLauncherForeground = launcherPackages.Contains(packageName!);
            return RecomputeLocked();
        }
    }

    public VisibilityTransition OnHomeKeyPressed()
    {
        lock (_lock)
        {
            if (!_screenOn || _keyguardLocked)
                return new VisibilityTransition(OnVisibleMode.None, OnVisibleMode.None);

            _isLauncherForeground = true;
            return RecomputeLocked();
        }
    }

    private VisibilityTransition RecomputeLocked()
    {
        bool nextLockVisible = _screenOn && _keyguardLocked;
        bool nextHomeVisible = _screenOn && !_keyguardLocked && _isLauncherForeground == true;

        var lockAction = TransitionOf(_lockVisible, nextLockVisible);
        var homeAction = TransitionOf(_homeVisible, nextHomeVisible);

        _lockVisible = nextLockVisible;
        _homeVisible = nextHomeVisible;

        return new VisibilityTransition(homeAction, lockAction);
    }

    private static OnVisibleMode TransitionOf(bool previous, bool next) => (previous, next) switch
    {
        (false, true) => OnVisibleMode.Reveal,
        (true, false) => OnVisibleMode.Hide,
        _ => OnVisibleMode.None
    };
}
