using System.Threading;

namespace Screen_Painter;

/// <summary>
/// Process-wide reentrancy flag so a double tap cannot push the same page twice before the first push
/// finishes. Kept free of MAUI types so it links into the unit-test assembly; navigation itself
/// lives in <see cref="ShellHelper"/>.
/// </summary>
public static class NavigationGuard
{
    private static int _inFlight;

    public static bool IsNavigating => Volatile.Read(ref _inFlight) == 1;

    /// <summary>Returns false when a navigation is already running; the caller must then do nothing.</summary>
    public static bool TryEnter() => Interlocked.CompareExchange(ref _inFlight, 1, 0) == 0;

    /// <summary>Call from a finally block, or a failed navigation locks out all later ones.</summary>
    public static void Exit() => Interlocked.Exchange(ref _inFlight, 0);
}
