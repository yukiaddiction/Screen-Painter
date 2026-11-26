using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Screen_Painter.ViewModels;

/// <summary>
/// The dialogs a view model may show, abstracted so dialog decisions live in the view model and
/// can be tested instead of calling <c>ShellHelper</c> directly.
/// </summary>
public interface IDialogService
{
    Task DisplayAlertAsync(string title, string message, string cancel);

    Task<bool> DisplayAlertAsync(string title, string message, string accept, string cancel);

    Task<string?> DisplayPromptAsync(
        string title,
        string message,
        string accept = "OK",
        string cancel = "Cancel",
        string? placeholder = null,
        Keyboard? keyboard = null,
        string? initialValue = null);

    Task<string?> DisplayActionSheetAsync(string title, string cancel, string? destruction, params string[] buttons);
}
