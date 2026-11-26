using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.Services;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class CollectionsPage : ContentPage
{
    private readonly CollectionsViewModel _viewModel;
    private readonly IUpdateCheckService _updateCheckService;
    private static bool _startupUpdateCheckDone;
    private static bool _collectionsDirty;

    private bool _loaded;
    private int _firstVisibleIndex;

    public CollectionsPage(CollectionsViewModel viewModel, IUpdateCheckService updateCheckService)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
        _updateCheckService = updateCheckService;
    }

    /// <summary>
    /// Called by pages that change a collection, so Browse reloads only then; reloading on every
    /// return (back, tab switch, resume) re-listed the sources and lost the scroll position.
    /// </summary>
    public static void MarkCollectionsDirty() => _collectionsDirty = true;

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        _viewModel.IsPageVisible = true;

        bool dirty = _collectionsDirty;
        _collectionsDirty = false;

        if (!_loaded || dirty)
        {
            try
            {
                await _viewModel.LoadCollectionsAsync();
                _loaded = true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Browse OnAppearing Error]: {ex}");
            }

            await RestoreScrollPositionAsync(dirty);
        }

        if (!_startupUpdateCheckDone)
        {
            _startupUpdateCheckDone = true;
            _ = TriggerAutoUpdateCheckAsync();
        }
    }

    private void OnBrowseScrolled(object sender, ItemsViewScrolledEventArgs e)
    {
        _firstVisibleIndex = e.FirstVisibleItemIndex;
    }

    /// <summary>The delay lets the CollectionView realise the reloaded items before scrolling to them.</summary>
    private async Task RestoreScrollPositionAsync(bool afterReload)
    {
        if (!afterReload || _firstVisibleIndex <= 0)
            return;

        int index = _firstVisibleIndex;
        await Task.Delay(50);
        try
        {
            if (index < _viewModel.Collections.Count)
                BrowseView.ScrollTo(index, -1, ScrollToPosition.Start, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Browse ScrollRestore Error]: {ex}");
        }
    }

    /// <summary>"+" navigates straight into the new collection, so Browse is stale on return; the command does the work.</summary>
    private void OnAddCollectionClicked(object sender, EventArgs e) => MarkCollectionsDirty();

    private async Task TriggerAutoUpdateCheckAsync()
    {
        try
        {
            if (!Microsoft.Maui.Storage.Preferences.Default.Get(AppConstants.AutoUpdateCheckPreferenceKey, true))
                return;

            var result = await _updateCheckService.CheckForUpdateAsync(bypassCooldown: false);

            if (result.UpdateAvailable)
            {
                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    bool open = await Shell.Current.DisplayAlert(
                        "Update Available",
                        $"Screen Painter v{result.LatestVersion} is available on GitHub.\n\n{result.ReleaseNotes}",
                        "Open Release Page",
                        "Later");
                    if (open && !string.IsNullOrEmpty(result.ReleaseUrl))
                        await Microsoft.Maui.ApplicationModel.Browser.Default.OpenAsync(result.ReleaseUrl, Microsoft.Maui.ApplicationModel.BrowserLaunchMode.SystemPreferred);
                });
            }
        }
        catch
        {
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();

        // Order matters: stop accepting preview paths before cancelling, so none lands after the page is gone.
        _viewModel.IsPageVisible = false;
        _viewModel.CancelPreviewLoading();
    }

    private void OnTileTapped(object sender, TappedEventArgs e)
    {
        try
        {
            if (e.Parameter is WallpaperCollection collection)
            {
                _viewModel.OpenGalleryCommand.Execute(collection);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Browse Tile Error]: {ex}");
        }
    }
}
