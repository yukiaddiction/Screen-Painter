using System;
using Microsoft.Maui.Controls;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class CollectionGalleryPage : ContentPage
{
    private readonly CollectionGalleryViewModel _viewModel;

    public CollectionGalleryPage(CollectionGalleryViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            // OnDisappearing cancelled the session; this page is alive again, so re-arm it before
            // anything asks for its token.
            _viewModel.ResumeSession();
            await _viewModel.RefreshOverridesAsync();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Gallery OnAppearing Error]: {ex}");
        }
    }

    protected override async void OnDisappearing()
    {
        base.OnDisappearing();
        try
        {
            // Cancel in-flight thumbnail/scan jobs so they can't keep the (otherwise
            // unreachable) ViewModel alive after navigating away.
            _viewModel.CancelSession();
            await _viewModel.SaveStateAndSuspendAsync();
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Gallery OnDisappearing Error]: {ex}");
        }
    }

    private void OnGalleryScrolled(object sender, ItemsViewScrolledEventArgs e)
    {
        _viewModel.OnScrolled(e.FirstVisibleItemIndex, e.LastVisibleItemIndex);
    }

    private async void OnBackClicked(object sender, EventArgs e)
    {
        try
        {
            await Shell.Current.GoToAsync("..");
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Gallery Back Error]: {ex}");
        }
    }

    private async void OnImageSelected(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (e.CurrentSelection.FirstOrDefault() is not GalleryImageItem item)
                return;

            GalleryView.SelectedItem = null;
            await _viewModel.OpenViewerAsync(item);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Gallery Selection Error]: {ex}");
            await ShellHelper.DisplayAlert("Cannot Open Preview", ex.Message, "OK");
        }
    }
}
