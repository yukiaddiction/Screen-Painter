using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace Screen_Painter.Views;

public class BaseContentPage : ContentPage
{
    /// <summary>Logs navigation failures instead of letting them escape the caller's async void handler.</summary>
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
