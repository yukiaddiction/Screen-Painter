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
        _viewModel.CollectionsChanged += OnCollectionsChanged;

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
                // The view model decides whether this is a real change or the OneWay binding
                // echoing the item's current state; the page only forwards the event.
                await _viewModel.ToggleCollectionFromSwitchAsync(collection, e.Value);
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

    /// <summary>
    /// The overflow sheet, the delete confirmation and the action each entry maps to all live in
    /// <see cref="CollectionsViewModel.ShowCollectionActionsCommand"/>; the page only forwards the
    /// tap so it and the view model cannot disagree about what the menu does.
    /// </summary>
    private void OnRowMoreClicked(object sender, EventArgs e)
    {
        try
        {
            if (sender is Button button && button.CommandParameter is WallpaperCollection collection &&
                _viewModel.ShowCollectionActionsCommand.CanExecute(collection))
            {
                _viewModel.ShowCollectionActionsCommand.Execute(collection);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RotationPage More Error]: {ex}");
        }
    }

    /// <summary>
    /// Browse caches its list, so a collection removed by the view model has to mark that cache
    /// stale. Keeping the signal an event keeps the page-name knowledge out of the view model.
    /// </summary>
    private void OnCollectionsChanged(object? sender, EventArgs e) => CollectionsPage.MarkCollectionsDirty();

    /// <summary>
    /// Creating a collection navigates straight into it, so Browse is stale by the time it shows
    /// again. The command binding still does the work; this only records the change.
    /// </summary>
    private void OnAddCollectionClicked(object sender, EventArgs e) => CollectionsPage.MarkCollectionsDirty();
}
