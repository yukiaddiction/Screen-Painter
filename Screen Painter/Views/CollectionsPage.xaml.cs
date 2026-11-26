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

    /// <summary>
    /// Set by whatever page actually changes a collection (create, save, delete) so Browse reloads
    /// exactly once on its next appearance. Without it every return — a back navigation, a tab
    /// switch, a resumed app — re-listed the sources and threw the scroll position away.
    /// </summary>
    private static bool _collectionsDirty;

    private bool _loaded;
    private int _firstVisibleIndex;

    public CollectionsPage(CollectionsViewModel viewModel, IUpdateCheckService updateCheckService)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
        _updateCheckService = updateCheckService;
    }

    /// <summary>Marks the cached Browse list stale; it refreshes on its next appearance.</summary>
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

    /// <summary>
    /// A full reload rebuilds the item list, so put the viewport back where the user left it.
    /// The short delay lets the CollectionView realise the new items first; a stale index is not
    /// worth an exception, so failures go to the debug log.
    /// </summary>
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

    /// <summary>
    /// Tapping "+" creates a collection and navigates straight into it, so Browse is already stale
    /// when it next appears. The command binding is untouched; this only records the change.
    /// </summary>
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

        // Order matters: stop accepting new preview paths before cancelling the load, so nothing
        // can slip a path onto a tile after the activity is gone.
        _viewModel.IsPageVisible = false;
        _viewModel.CancelPreviewLoading();
    }

    /// <summary>
    /// Tapping a tile opens its pictures. Everything else a collection can do (enable, apply now,
    /// delete, configure) now lives in the Rotate tab, which is what keeps these cards to a
    /// picture and a name.
    /// </summary>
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
