using System;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class CollectionDetailPage : BaseContentPage
{
    private readonly CollectionDetailViewModel _viewModel;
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

    /// <summary>Marks Browse stale only if Save or Re-apply was tapped, so Browse keeps its scroll otherwise.</summary>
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

    private void OnAddLocalFolderClicked(object sender, EventArgs e)
    {
        if (_viewModel.PickLocalFolderCommand.CanExecute(null))
            _viewModel.PickLocalFolderCommand.Execute(null);
    }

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
