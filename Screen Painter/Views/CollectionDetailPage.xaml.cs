using System;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class CollectionDetailPage : BaseContentPage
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

    /// <summary>
    /// The page only forwards the tap; picking the folder and deciding what to do with the result
    /// is the view model's command.
    /// </summary>
    private void OnAddLocalFolderClicked(object sender, EventArgs e)
    {
        if (_viewModel.PickLocalFolderCommand.CanExecute(null))
            _viewModel.PickLocalFolderCommand.Execute(null);
    }

    /// <summary>
    /// Forwards the one-time re-pick for a folder that still holds an absolute path from before the
    /// Storage Access Framework migration.
    /// </summary>
    private void OnRepickFolderClicked(object sender, EventArgs e)
    {
        try
        {
            if (sender is not Button button || button.CommandParameter is not FolderSource folder)
                return;

            if (_viewModel.RepickFolderCommand.CanExecute(folder))
                _viewModel.RepickFolderCommand.Execute(folder);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CollectionDetail Re-pick Folder Error]: {ex}");
        }
    }

    private async void OnBackClicked(object sender, EventArgs e) => await GoBackAsync("CollectionDetail");
}
