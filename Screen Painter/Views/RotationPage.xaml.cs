using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class RotationPage : ContentPage
{
    private readonly CollectionsViewModel _viewModel;
    private bool _isInitialLoading;

    public RotationPage(CollectionsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _viewModel.CollectionsChanged += OnCollectionsChanged;

        // This tab shows schedule state only; skip the collage scan Browse already ran.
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
                // The view model filters out the OneWay binding echoing the item's current state.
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

    /// <summary>Signalled via an event so the view model never needs to know about Browse's page cache.</summary>
    private void OnCollectionsChanged(object? sender, EventArgs e) => CollectionsPage.MarkCollectionsDirty();

    /// <summary>Creating navigates straight into the new collection, so Browse is stale on return; the command does the work.</summary>
    private void OnAddCollectionClicked(object sender, EventArgs e) => CollectionsPage.MarkCollectionsDirty();
}
