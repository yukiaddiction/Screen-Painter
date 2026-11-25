using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.Services;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Imaging;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Storage;
using Screen_Painter.Services.Wallpaper;

namespace Screen_Painter.ViewModels;

/// <summary>
/// Full-screen picture preview: one picture at a time, swiped from the gallery's live list, with a
/// lock-screen clock overlay and a floating action dock.
/// </summary>
/// <remarks>
/// The gallery hands its own <see cref="ObservableCollection{T}"/> over through Shell query
/// parameters, so swiping browses exactly the pictures the user was already scrolling  Eno second
/// folder scan, no second pagination. High-resolution preview files are resolved through the
/// existing thumbnail service, one at a time around the current position.
/// </remarks>
public class ImageViewerViewModel : BaseViewModel, IQueryAttributable
{
    private readonly ICollectionScheduler _scheduler;
    private readonly IThumbnailService _thumbnailService;
    private readonly IWallpaperActionService _wallpaperActions;

    private ObservableCollection<GalleryImageItem> _items = new();
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _previewCts;
    private WallpaperCollection? _collection;
    private string _collectionId = string.Empty;
    private int _index;
    private bool _initialized;

    public ImageViewerViewModel(
        ICollectionScheduler scheduler,
        IThumbnailService thumbnailService,
        IWallpaperActionService wallpaperActions)
    {
        _scheduler = scheduler;
        _thumbnailService = thumbnailService;
        _wallpaperActions = wallpaperActions;

        Title = "Preview";

        NextCommand = new AsyncCommand(async () => await StepAsync(1));
        PreviousCommand = new AsyncCommand(async () => await StepAsync(-1));
        ToggleChromeCommand = new AsyncCommand(() => { IsChromeVisible = !IsChromeVisible; return Task.CompletedTask; });
        ApplyCommand = new AsyncCommand(async () => await ApplyCurrentAsync());
        FrameCommand = new AsyncCommand(async () => await FrameCurrentAsync());
        CloseCommand = new AsyncCommand(async () => await CloseAsync());
    }

    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand ToggleChromeCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand FrameCommand { get; }
    public ICommand CloseCommand { get; }

    public string? CurrentImageSource
    {
        get => _currentImageSource;
        set
        {
            if (SetProperty(ref _currentImageSource, value))
            {
                OnPropertyChanged(nameof(HasImage));
            }
        }
    }
    private string? _currentImageSource;

    public bool HasImage => !string.IsNullOrEmpty(_currentImageSource);

    /// <summary>
    /// High-resolution preview drawn over the gallery thumbnail. It is kept in its own property so
    /// the visible image element never has its Source swapped mid-life (which repaints badly on
    /// some platforms): the thumbnail is set once and the preview is layered on top when ready.
    /// </summary>
    public string? PreviewImageSource
    {
        get => _previewImageSource;
        set
        {
            if (SetProperty(ref _previewImageSource, value))
            {
                OnPropertyChanged(nameof(HasPreview));
            }
        }
    }
    private string? _previewImageSource;

    public bool HasPreview => !string.IsNullOrEmpty(_previewImageSource);

    public string CounterText
    {
        get => _counterText;
        set => SetProperty(ref _counterText, value);
    }
    private string _counterText = string.Empty;

    public string CollectionName
    {
        get => _collectionName;
        set => SetProperty(ref _collectionName, value);
    }
    private string _collectionName = string.Empty;

    /// <summary>Live lock-screen clock, refreshed once a second while the page is visible.</summary>
    public string ClockTime
    {
        get => _clockTime;
        set => SetProperty(ref _clockTime, value);
    }
    private string _clockTime = string.Empty;

    public string ClockDate
    {
        get => _clockDate;
        set => SetProperty(ref _clockDate, value);
    }
    private string _clockDate = string.Empty;

    public bool IsChromeVisible
    {
        get => _isChromeVisible;
        set => SetProperty(ref _isChromeVisible, value);
    }
    private bool _isChromeVisible = true;

    /// <summary>
    /// Only a local folder's identifier is a file the wallpaper service can read. A cloud
    /// identifier is a remote id, and applying the cached preview instead would silently apply a
    /// downscaled copy, so the apply action is hidden rather than faked.
    /// </summary>
    public bool CanApplyDirectly
    {
        get => _canApplyDirectly;
        set => SetProperty(ref _canApplyDirectly, value);
    }
    private bool _canApplyDirectly;

    private GalleryImageItem? CurrentItem =>
        _index >= 0 && _index < _items.Count ? _items[_index] : null;

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("items", out var itemsObj) &&
            itemsObj is ObservableCollection<GalleryImageItem> items)
        {
            _items = items;
        }

        if (query.TryGetValue("index", out var indexObj) && indexObj is int index)
        {
            _index = Math.Clamp(index, 0, Math.Max(0, _items.Count - 1));
        }

        if (query.TryGetValue("collectionId", out var collectionObj) && collectionObj is string collectionId)
        {
            _collectionId = collectionId;
        }

        _initialized = false;
    }

    /// <summary>Called by the page when it appears; safe to call more than once.</summary>
    public async Task InitializeAsync()
    {
        if (_initialized)
            return;

        _initialized = true;

        try
        {
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();

            UpdateClock();

            if (_collection == null && !string.IsNullOrEmpty(_collectionId))
            {
                _collection = await _scheduler.GetCollectionByIdAsync(_collectionId);
            }

            if (_collection != null)
            {
                CollectionName = _collection.Name;
            }

            UpdateCounter();
            await LoadCurrentAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ImageViewer Init Error]: {ex.Message}");
        }
    }

    public void UpdateClock()
    {
        var now = DateTime.Now;
        ClockTime = now.ToString("HH:mm");
        ClockDate = now.ToString("dddd, d MMMM");
    }

    private async Task StepAsync(int delta)
    {
        if (_items.Count == 0)
            return;

        var next = Math.Clamp(_index + delta, 0, _items.Count - 1);
        if (next == _index)
            return;

        _index = next;
        UpdateCounter();
        await LoadCurrentAsync();
    }

    private void UpdateCounter()
    {
        CounterText = _items.Count == 0 ? string.Empty : $"{_index + 1} / {_items.Count}";
    }

    private async Task LoadCurrentAsync()
    {
        var item = CurrentItem;
        if (item == null || _collection == null)
        {
            CurrentImageSource = null;
            PreviewImageSource = null;
            CanApplyDirectly = false;
            return;
        }

        var folder = _collection.Folders?.FirstOrDefault(f => string.Equals(f.Id, item.FolderId, StringComparison.OrdinalIgnoreCase));
        CanApplyDirectly = folder?.Type == StorageType.Local;

        // The gallery thumbnail paints immediately; the high-resolution preview then layers on top.
        CurrentImageSource = item.ThumbnailPath;
        PreviewImageSource = null;

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = new CancellationTokenSource();
        var token = _previewCts.Token;

        if (folder == null)
            return;

        try
        {
            var path = await _thumbnailService.GetOrCreatePreviewAsync(folder, item.Identifier, token);
            if (token.IsCancellationRequested)
                return;

            if (!string.IsNullOrEmpty(path) && ReferenceEquals(CurrentItem, item))
            {
                await MainThread.InvokeOnMainThreadAsync(() => PreviewImageSource = path);
            }

            // Warm the two neighbours so the next swipe is instant. Deliberately not awaited: waiting
            // here made a swipe queue behind the previous picture's preload, so a quick second swipe
            // arrived while the command was still running and was dropped.
            _ = PreloadNeighboursAsync(token);
        }
        catch (OperationCanceledException)
        {
            // Swiped away  Eexpected.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ImageViewer Preview Error]: {ex.Message}");
        }
    }

    private Task PreloadNeighbourAsync(int index, CancellationToken token)
    {
        if (index < 0 || index >= _items.Count || token.IsCancellationRequested)
            return Task.CompletedTask;

        var item = _items[index];
        var folder = _collection?.Folders?.FirstOrDefault(f => string.Equals(f.Id, item.FolderId, StringComparison.OrdinalIgnoreCase));
        if (folder == null)
            return Task.CompletedTask;

        return _thumbnailService.GetOrCreatePreviewAsync(folder, item.Identifier, token);
    }

    /// <summary>
    /// Runs the neighbour warm-up without a caller waiting on it. Exceptions are observed here because
    /// nothing else holds the task: an unobserved cancellation would otherwise surface as a crash.
    /// </summary>
    private async Task PreloadNeighboursAsync(CancellationToken token)
    {
        try
        {
            await Task.WhenAll(PreloadNeighbourAsync(_index - 1, token), PreloadNeighbourAsync(_index + 1, token));
        }
        catch (OperationCanceledException)
        {
            // Swiped away — expected.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ImageViewer Preload Error]: {ex.Message}");
        }
    }

    private async Task ApplyCurrentAsync()
    {
        var item = CurrentItem;
        if (item == null || _collection == null || !CanApplyDirectly)
            return;

        try
        {
            IsBusy = true;
            var outcome = await _wallpaperActions.ApplyCollectionImageAsync(_collection, item.Identifier);

            if (outcome == WallpaperApplyOutcome.Applied)
            {
                await ShellHelper.DisplayAlert("Wallpaper Applied", $"Applied to {_collection.Target}.", "OK");
            }
            else
            {
                await ShellHelper.DisplayAlert("Not Applied", "The wallpaper could not be set on this device.", "OK");
            }
        }
        catch (Exception ex)
        {
            await ShellHelper.DisplayAlert("Apply Error", ex.Message, "OK");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task FrameCurrentAsync()
    {
        var item = CurrentItem;
        if (item == null || string.IsNullOrEmpty(_collectionId))
            return;

        var route = $"ImageEditorPage?collectionId={Uri.EscapeDataString(_collectionId)}" +
                    $"&imageKey={Uri.EscapeDataString(item.Key)}" +
                    $"&identifier={Uri.EscapeDataString(item.Identifier)}" +
                    $"&folderId={Uri.EscapeDataString(item.FolderId)}";
        if (!string.IsNullOrEmpty(item.ThumbnailPath))
        {
            route += $"&previewPath={Uri.EscapeDataString(item.ThumbnailPath)}";
        }

        await ShellHelper.GoToAsync(route);
    }

    private static Task CloseAsync() => ShellHelper.GoToAsync("..");

    public void CancelSession()
    {
        _sessionCts?.Cancel();
        _previewCts?.Cancel();
    }
}
