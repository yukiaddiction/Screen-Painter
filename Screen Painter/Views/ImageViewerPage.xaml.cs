using System;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class ImageViewerPage : ContentPage
{
    private readonly ImageViewerViewModel _viewModel;
    private IDispatcherTimer? _clock;

    public ImageViewerPage(ImageViewerViewModel viewModel)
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
            await _viewModel.InitializeAsync();

            // Owned by the page rather than the view model so it can never outlive the view it ticks.
            _clock = Dispatcher.CreateTimer();
            _clock.Interval = TimeSpan.FromSeconds(1);
            _clock.Tick += OnClockTick;
            _clock.Start();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ImageViewer OnAppearing Error]: {ex}");
        }
    }

    private void OnClockTick(object? sender, EventArgs e) => _viewModel.UpdateClock();

    protected override void OnDisappearing()
    {
        if (_clock != null)
        {
            _clock.Stop();
            _clock.Tick -= OnClockTick;
            _clock = null;
        }

        _viewModel.CancelSession();
        base.OnDisappearing();
    }
}
