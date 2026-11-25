using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

/// <summary>
/// Rotation tab root: one dense row per collection showing what will run and when, with the
/// enable switch and an overflow menu for the actions that would otherwise clutter the row.
/// Tapping a row opens that collection's rotation configuration.
/// </summary>
public partial class RotationPage : ContentPage
{
    private readonly CollectionsViewModel _viewModel;
    private bool _isInitialLoading;

    public RotationPage(CollectionsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;

        // This tab shows scheduling state, not pictures. Clearing the flag stops the collage
        // scan running a second time for the same collections the Browse tab already loaded.
        _viewModel.LoadPreviewImages = false;

        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            _isInitialLoading = true;
            await _viewModel.LoadCollectionsAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RotationPage OnAppearing Error]: {ex}");
        }
        finally
        {
            _isInitialLoading = false;
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.CancelPreviewLoading();
    }

    private async void OnSwitchToggled(object sender, ToggledEventArgs e)
    {
        if (_isInitialLoading)
            return;

        try
        {
            if (sender is Switch switchControl && switchControl.BindingContext is WallpaperCollection collection)
            {
                if (collection.IsEnabled != e.Value)
                {
                    await _viewModel.ToggleCollectionAsync(collection, e.Value);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RotationPage Toggle Error]: {ex}");
        }
    }

    private async void OnRowTapped(object sender, TappedEventArgs e)
    {
        try
        {
            if (e.Parameter is string collectionId && !string.IsNullOrEmpty(collectionId))
            {
                await ShellHelper.GoToAsync($"CollectionDetailPage?id={collectionId}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RotationPage RowTap Error]: {ex}");
        }
    }

    private async void OnRowMoreClicked(object sender, EventArgs e)
    {
        try
        {
            if (sender is not Button button || button.CommandParameter is not WallpaperCollection collection)
                return;

            string? action = await DisplayActionSheet(collection.Name, "Cancel", null,
                "Apply now", "Open pictures", "Delete collection");

            switch (action)
            {
                case "Apply now":
                    _viewModel.ApplyNowCommand.Execute(collection);
                    break;

                case "Open pictures":
                    _viewModel.OpenGalleryCommand.Execute(collection);
                    break;

                case "Delete collection":
                    bool confirmed = await ShellHelper.DisplayAlert(
                        "Delete Collection",
                        $"Delete '{collection.Name}'? The pictures themselves are not touched.",
                        "Delete",
                        "Cancel");
                    if (confirmed)
                    {
                        _viewModel.DeleteCollectionCommand.Execute(collection);
                        // Browse caches its list; a deleted collection must not stay on it.
                        CollectionsPage.MarkCollectionsDirty();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RotationPage More Error]: {ex}");
        }
    }

    /// <summary>
    /// Creating a collection navigates straight into it, so Browse is stale by the time it shows
    /// again. The command binding still does the work; this only records the change.
    /// </summary>
    private void OnAddCollectionClicked(object sender, EventArgs e) => CollectionsPage.MarkCollectionsDirty();
}
