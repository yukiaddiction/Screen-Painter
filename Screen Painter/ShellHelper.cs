using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Screen_Painter;

public static class ShellHelper
{
    public static Task DisplayAlert(string title, string message, string cancel)
        => Shell.Current?.DisplayAlert(title, message, cancel) ?? Task.CompletedTask;

    public static Task<bool> DisplayAlert(string title, string message, string accept, string cancel)
        => Shell.Current?.DisplayAlert(title, message, accept, cancel) ?? Task.FromResult(false);

    public static Task<string?> DisplayPromptAsync(string title, string message, string accept = "OK", string cancel = "Cancel", string? placeholder = null, Keyboard? keyboard = null, string? initialValue = null)
        => Shell.Current?.DisplayPromptAsync(title, message, accept, cancel, placeholder, AppConstants.PromptMaxLength, keyboard, initialValue ?? string.Empty) ?? Task.FromResult<string?>(null);

    public static Task<string?> DisplayActionSheet(string title, string cancel, string? destruction, params string[] buttons)
        => Shell.Current?.DisplayActionSheet(title, cancel, destruction, buttons) ?? Task.FromResult<string?>(null);

    /// <summary>
    /// Navigates through <see cref="NavigationGuard"/>, so a double tap on any "open this" gesture
    /// pushes one page instead of two. Navigation is a no-op while another navigation is running.
    /// </summary>
    public static Task GoToAsync(string route)
    {
        if (!NavigationGuard.TryEnter())
            return Task.CompletedTask;

        return NavigateGuardedAsync(route);
    }

    public static Task GoToAsync(string route, IDictionary<string, object> parameters)
    {
        if (!NavigationGuard.TryEnter())
            return Task.CompletedTask;

        return NavigateGuardedAsync(route, parameters);
    }

    private static async Task NavigateGuardedAsync(string route)
    {
        try
        {
            if (Shell.Current != null)
                await Shell.Current.GoToAsync(route);
        }
        finally
        {
            NavigationGuard.Exit();
        }
    }

    private static async Task NavigateGuardedAsync(string route, IDictionary<string, object> parameters)
    {
        try
        {
            if (Shell.Current != null)
                await Shell.Current.GoToAsync(route, parameters);
        }
        finally
        {
            NavigationGuard.Exit();
        }
    }
}
