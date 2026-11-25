using System.Threading;

namespace Screen_Painter;

/// <summary>
/// The reentrancy flag behind Shell navigation.
///
/// <para>
/// Every "open this" gesture is a tap handler, and a tap handler that starts navigation can fire
/// twice before the first push finishes. The second push lands on top of the first, so the page
/// appears twice in the stack and back has to be pressed twice. One shared flag drops the second
/// request while the first is still in flight.
/// </para>
///
/// <para>
/// Kept free of Shell and MAUI types so it compile-links into the unit-test assembly; the actual
/// navigation stays in <see cref="ShellHelper"/>.
/// </para>
/// </summary>
public static class NavigationGuard
{
    private static int _inFlight;

    /// <summary>True while a navigation is in flight.</summary>
    public static bool IsNavigating => Volatile.Read(ref _inFlight) == 1;

    /// <summary>
    /// Claims the navigation slot. Returns false when a navigation is already running, in which
    /// case the caller must do nothing.
    /// </summary>
    public static bool TryEnter() => Interlocked.CompareExchange(ref _inFlight, 1, 0) == 0;

    /// <summary>Releases the slot. Must be called in a finally block.</summary>
    public static void Exit() => Interlocked.Exchange(ref _inFlight, 0);
}
