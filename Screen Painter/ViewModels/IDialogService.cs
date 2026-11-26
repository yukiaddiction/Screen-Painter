using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Screen_Painter.ViewModels;

/// <summary>
/// The dialogs a view model is allowed to show. Commands used to reach for
/// <c>ShellHelper</c> (and before that the page's code-behind) directly, which made the decision
/// untestable and split it between the page and its view model.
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
