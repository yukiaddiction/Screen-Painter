using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Default <see cref="IDialogService"/> that forwards to the current Shell page. It keeps the
/// existing presentation untouched while letting view models depend on the abstraction; register
/// a replacement in <c>MauiProgram</c> when tests or another shell need to intercept dialogs.
/// </summary>
public sealed class ShellDialogService : IDialogService
{
    public Task DisplayAlertAsync(string title, string message, string cancel)
        => ShellHelper.DisplayAlert(title, message, cancel);

    public Task<bool> DisplayAlertAsync(string title, string message, string accept, string cancel)
        => ShellHelper.DisplayAlert(title, message, accept, cancel);

    public Task<string?> DisplayPromptAsync(
        string title,
        string message,
        string accept = "OK",
        string cancel = "Cancel",
        string? placeholder = null,
        Keyboard? keyboard = null,
        string? initialValue = null)
        => ShellHelper.DisplayPromptAsync(title, message, accept, cancel, placeholder, keyboard, initialValue);

    public Task<string?> DisplayActionSheetAsync(string title, string cancel, string? destruction, params string[] buttons)
        => ShellHelper.DisplayActionSheet(title, cancel, destruction, buttons);
}
