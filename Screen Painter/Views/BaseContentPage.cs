using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Screen_Painter.Views;

/// <summary>
/// Shared page plumbing. The three pushed pages all had the same back handler: navigate one level
/// up, and turn an exception during navigation into one debug line instead of an unobserved async
/// void failure. Only the log prefix differed, so it is a parameter rather than a copy of the
/// try/catch.
/// </summary>
public class BaseContentPage : ContentPage
{
    /// <summary>
    /// Navigates back one page. <paramref name="logLabel"/> keeps each page's existing debug
    /// prefix (<c>[Gallery Back Error]</c>, and so on).
    /// </summary>
    protected async Task GoBackAsync(string logLabel)
    {
        try
        {
            await ShellHelper.GoToAsync("..");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[{logLabel} Back Error]: {ex}");
        }
    }
}
