using Screen_Painter;

namespace ScreenPainter.Tests;

/// <summary>
/// The reentrancy flag that keeps a double tap from pushing the same page twice.
/// </summary>
public class NavigationGuardTests
{
    [Fact]
    public void OnlyOneNavigationCanBeInFlight()
    {
        Assert.True(NavigationGuard.TryEnter());
        try
        {
            Assert.True(NavigationGuard.IsNavigating);
            Assert.False(NavigationGuard.TryEnter());
        }
        finally
        {
            NavigationGuard.Exit();
        }

        Assert.False(NavigationGuard.IsNavigating);
    }

    [Fact]
    public void TheGuardIsReleasedForTheNextNavigation()
    {
        Assert.True(NavigationGuard.TryEnter());
        NavigationGuard.Exit();

        Assert.True(NavigationGuard.TryEnter());
        NavigationGuard.Exit();
    }

    [Fact]
    public void ASecondEnterWhileInFlight_DoesNotLeakTheSlot()
    {
        Assert.True(NavigationGuard.TryEnter());
        Assert.False(NavigationGuard.TryEnter());
        Assert.False(NavigationGuard.TryEnter());

        // Releasing once must be enough: the failed attempts never owned the slot.
        NavigationGuard.Exit();

        Assert.False(NavigationGuard.IsNavigating);
        Assert.True(NavigationGuard.TryEnter());
        NavigationGuard.Exit();
    }
}
