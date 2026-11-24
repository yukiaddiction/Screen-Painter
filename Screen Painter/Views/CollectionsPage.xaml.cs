using System;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.Services;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class CollectionsPage : ContentPage
{
    private readonly CollectionsViewModel _viewModel;
    private static bool _startupUpdateCheckDone;

    public CollectionsPage(CollectionsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            await _viewModel.LoadCollectionsAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Browse OnAppearing Error]: {ex}");
        }

        if (!_startupUpdateCheckDone)
        {
            _startupUpdateCheckDone = true;
            _ = TriggerAutoUpdateCheckAsync();
        }
    }

    private static async System.Threading.Tasks.Task TriggerAutoUpdateCheckAsync()
    {
        try
        {
            if (!Microsoft.Maui.Storage.Preferences.Default.Get(AppConstants.AutoUpdateCheckPreferenceKey, true))
                return;

            var updateService = ServiceAccessor.GetService<IUpdateCheckService>();
            if (updateService == null)
                return;

            var result = await updateService.CheckForUpdateAsync(bypassCooldown: false);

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
