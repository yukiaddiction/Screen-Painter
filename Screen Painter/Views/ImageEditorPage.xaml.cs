using Microsoft.Maui.Controls;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class ImageEditorPage : ContentPage
{
    private readonly ImageEditorViewModel _viewModel;

    public ImageEditorPage(ImageEditorViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    private void OnPreviewPanUpdated(object sender, PanUpdatedEventArgs e)
    {
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _viewModel.BeginPan();
                break;
            case GestureStatus.Running:
                _viewModel.UpdatePan(e.TotalX, e.TotalY);
                break;
        }
    }

    private void OnPreviewPinchUpdated(object sender, PinchGestureUpdatedEventArgs e)
    {
        if (e.Status == GestureStatus.Started)
        {
            _viewModel.BeginPinch();
        }
        else if (e.Status == GestureStatus.Running)
        {
            _viewModel.UpdatePinch(e.Scale);
        }
    }

    private async void OnBackClicked(object sender, EventArgs e)
    {
        try
        {
            await ShellHelper.GoToAsync("..");
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ImageEditor Back Error]: {ex}");
        }
    }

    /// <summary>
    /// Dropping the per-image framing hands this picture back to the collection default, so the
    /// hand-placed framing the user may have spent time on is discarded only after a confirmation.
    /// </summary>
    private async void OnRemoveOverrideClicked(object sender, EventArgs e)
    {
        try
        {
            bool confirmed = await ShellHelper.DisplayAlert(
                "Remove Per-Image Override",
                "This picture will use the collection's framing again. The framing you set by hand for it is discarded.",
                "Remove",
                "Cancel");

            if (confirmed && _viewModel.RemoveOverrideCommand.CanExecute(null))
            {
                _viewModel.RemoveOverrideCommand.Execute(null);
            }
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ImageEditor Remove Override Error]: {ex}");
        }
    }
}
