using System;
using System.Threading;
using CommunityToolkit.Maui.Storage;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class CollectionDetailPage : ContentPage
{
    private readonly CollectionDetailViewModel _viewModel;

    /// <summary>
    /// Set when "Save Collection" or "Re-apply &amp; Refresh" is tapped. Leaving the page after
    /// one of those persists the collection, which is what makes the Browse list stale.
    /// </summary>
    private bool _collectionPersisted;

    public CollectionDetailPage(CollectionDetailViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            await _viewModel.CheckCloudAccountsStatusAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CollectionDetailPage OnAppearing Error]: {ex}");
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        if (_collectionPersisted)
        {
            _collectionPersisted = false;
            CollectionsPage.MarkCollectionsDirty();
        }
    }

    private void OnCollectionPersistedClicked(object sender, EventArgs e) => _collectionPersisted = true;

    /// <summary>
    /// Removing a folder drops it from the collection on save, so it is confirmed first — the
    /// pictures themselves stay on disk either way.
    /// </summary>
    private async void OnRemoveFolderClicked(object sender, EventArgs e)
    {
        try
        {
            if (sender is not Button button || button.CommandParameter is not FolderSource folder)
                return;

            bool confirmed = await ShellHelper.DisplayAlert(
                "Remove Folder",
                $"Stop using '{folder.Name}' in this collection? The pictures themselves are not touched.",
                "Remove",
                "Cancel");

            if (confirmed && _viewModel.RemoveFolderCommand.CanExecute(folder))
            {
                _viewModel.RemoveFolderCommand.Execute(folder);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CollectionDetail Remove Folder Error]: {ex}");
        }
    }

    private async void OnAddLocalFolderClicked(object sender, EventArgs e)    {
        try
        {
            var result = await FolderPicker.Default.PickAsync(CancellationToken.None);
            if (result.IsSuccessful && result.Folder != null && !string.IsNullOrEmpty(result.Folder.Path))
            {
                if (_viewModel.AddLocalFolderCommand.CanExecute(result.Folder.Path))
                {
                    _viewModel.AddLocalFolderCommand.Execute(result.Folder.Path);
                }
            }
        }
        catch
        {
            string fallbackPath = await DisplayPromptAsync("Local Folder Path", "Enter local directory path on device:");
            if (!string.IsNullOrEmpty(fallbackPath))
            {
                _viewModel.AddLocalFolderCommand.Execute(fallbackPath);
            }
        }
    }

    private async void OnBackClicked(object sender, EventArgs e)
    {
        try
        {
            await ShellHelper.GoToAsync("..");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CollectionDetail Back Error]: {ex}");
        }
    }
}
