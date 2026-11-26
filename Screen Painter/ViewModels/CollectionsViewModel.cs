using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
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

public class CollectionsViewModel : BaseViewModel
{
    private readonly ICollectionScheduler _scheduler;
    private readonly ICacheManager _cacheManager;
    private readonly IStorageProviderResolver _providerResolver;
    private readonly IThumbnailService _thumbnailService;
    private readonly IWallpaperActionService _wallpaperActions;
    private readonly IDialogService _dialogs;
    private readonly IPermissionService _permissions;
    private readonly IBackgroundRotationLauncher _rotationLauncher;
    private CancellationTokenSource? _loadCts;

    /// <summary>
    /// True while the browse page is on screen. Image paths are only assigned to the collection
    /// tiles while this is set: a path assigned after the Android activity has been destroyed makes
    /// MAUI's image service queue a decode for a dead activity, which is what filled the log with
    /// "You cannot start a load for a destroyed activity".
    /// </summary>
    public bool IsPageVisible { get; set; } = true;
    private readonly SemaphoreSlim _loadSemaphore = new(1, 1);
    private readonly ILogger<CollectionsViewModel> _logger;

    private const int PreviewCollageCount = 4;

    /// <summary>
    /// How long a collection keeps the collage picked for it. Returning to the Browse page inside
    /// this window reuses the selection instead of re-listing every folder; a changed folder set or
    /// an expired entry is what makes the tile resolve again.
    /// </summary>
    private static readonly TimeSpan PreviewCacheLifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, PreviewCacheEntry> _previewCache = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<WallpaperCollection> Collections { get; } = new();

    /// <summary>
    /// Whether loading a collection should also resolve its collage preview. The Browse tab wants
    /// it; the Rotation tab only shows scheduling state and clears this so the two tabs do not
    /// repeat the same folder scan and thumbnail work.
    /// </summary>
    public bool LoadPreviewImages { get; set; } = true;

    public ICommand LoadCollectionsCommand { get; }
    public ICommand AddCollectionCommand { get; }
    public ICommand ToggleCollectionCommand { get; }
    public ICommand DeleteCollectionCommand { get; }
    public ICommand ApplyNowCommand { get; }
    public ICommand OpenGalleryCommand { get; }
    public ICommand ShowCollectionActionsCommand { get; }

    /// <summary>
    /// Raised when a collection was removed from the list by a command rather than by the page, so
    /// a view that caches its list can mark itself stale without the view model knowing about pages.
    /// </summary>
    public event EventHandler? CollectionsChanged;

    public CollectionsViewModel(
        ICollectionScheduler scheduler,
        ICacheManager cacheManager,
        IStorageProviderResolver providerResolver,
        IThumbnailService thumbnailService,
        IWallpaperActionService wallpaperActions,
        ILogger<CollectionsViewModel> logger,
        IDialogService? dialogService = null,
        IPermissionService? permissionService = null,
        IBackgroundRotationLauncher? rotationLauncher = null)
    {
        _scheduler = scheduler;
        _cacheManager = cacheManager;
        _providerResolver = providerResolver;
        _thumbnailService = thumbnailService;
        _wallpaperActions = wallpaperActions;
        _logger = logger;
        _dialogs = dialogService ?? new ShellDialogService();
        _permissions = permissionService ?? new DefaultPermissionService(_dialogs);
        _rotationLauncher = rotationLauncher ?? new BackgroundRotationLauncher();
        Title = "Wallpaper Collections";

        LoadCollectionsCommand = new AsyncCommand(async () => await LoadCollectionsAsync());
        AddCollectionCommand = new AsyncCommand(async () => await AddCollectionAsync());
        ToggleCollectionCommand = new AsyncCommand<WallpaperCollection>(async (c) => await ToggleCollectionAsync(c));
        DeleteCollectionCommand = new AsyncCommand<WallpaperCollection>(async (c) => await DeleteCollectionAsync(c));
        ApplyNowCommand = new AsyncCommand<WallpaperCollection>(async (c) => await ApplyNowAsync(c));
        OpenGalleryCommand = new AsyncCommand<WallpaperCollection>(async (c) => await OpenGalleryAsync(c));
        ShowCollectionActionsCommand = new AsyncCommand<WallpaperCollection>(async (c) => await ShowCollectionActionsAsync(c));
    }

    /// <summary>
    /// The permission walkthrough belongs to <see cref="IPermissionService"/> so it runs once per
    /// app session instead of once per transient view-model instance, and so this page can ask
    /// again on every appearance without re-opening the prompts.
    /// </summary>
    public Task EnsureRequiredPermissionsAsync() => _permissions.EnsureRequiredPermissionsAsync();

    public void CancelPreviewLoading()
    {
        _loadCts?.Cancel();
    }

    public async Task LoadCollectionsAsync()
    {
        if (!await _loadSemaphore.WaitAsync(TimeSpan.Zero))
            return;

        try
        {
            IsRefreshing = true;

            try
            {
                await EnsureRequiredPermissionsAsync();

                var list = await _scheduler.GetAllCollectionsAsync();

                if (list.Any(c => c.IsEnabled))
                {
                    _rotationLauncher.StartIfNeeded();
                }

                Collections.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    var item = list[i];
                    item.IsPreviewLoading = LoadPreviewImages;
                    item.BentoTileHeight = BentoRhythm.ForIndex(i);
                    Collections.Add(item);
                }

                // The list is on screen now; the spinner belongs to the refresh, not to the
                // preview work that continues below.
                IsRefreshing = false;

                // Cancel any in-flight cloud count tasks from a previous load
                _loadCts?.Cancel();
                _loadCts?.Dispose();
                _loadCts = new CancellationTokenSource();
                var token = _loadCts.Token;

                _ = Task.Run(async () =>
                {
                    if (!LoadPreviewImages)
                        return;

                    var tasks = list.Select(async collection =>
                    {
                        try
                        {
                            if (token.IsCancellationRequested) return;
                            var sampleImages = await ResolveCollectionPreviewAsync(collection, token);
                            if (token.IsCancellationRequested) return;
                            MainThread.BeginInvokeOnMainThread(() =>
                            {
                                try
                                {
                                    if (!token.IsCancellationRequested && IsPageVisible)
                                    {
                                        collection.Preview1 = sampleImages.ElementAtOrDefault(0);
                                        collection.Preview2 = sampleImages.ElementAtOrDefault(1);
                                        collection.Preview3 = sampleImages.ElementAtOrDefault(2);
                                        collection.Preview4 = sampleImages.ElementAtOrDefault(3);
                                        collection.PreviewImagePath = sampleImages.FirstOrDefault();
                                        collection.IsPreviewLoading = false;
                                    }
                                }
                                catch (InvalidOperationException)
                                {
                                    // Activity destroyed — safe to ignore
                                }
                            });
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[Scan Background Error]: {ex.Message}");
                            MainThread.BeginInvokeOnMainThread(() =>
                            {
                                try { collection.IsPreviewLoading = false; }
                                catch (InvalidOperationException) { }
                            });
                        }
                    });

                    await Task.WhenAll(tasks);
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LoadCollectionsAsync Error]: {ex.Message}");
                IsRefreshing = false;
            }
        }
        finally
        {
            IsRefreshing = false;
            _loadSemaphore.Release();
        }
    }

    /// <summary>
    /// Picks the picture an Apply uses. Unlike the Browse collage this has to stay a full-size
    /// identifier: a thumbnail chosen here would be applied as a tiny wallpaper.
    /// </summary>
    private async Task<string?> ResolveRandomPreviewImageAsync(WallpaperCollection collection, CancellationToken ct = default)
    {
        var candidates = await CollectPreviewCandidatesAsync(collection, ct);
        if (candidates.Count == 0)
            return null;

        return RandomImagePicker.Pick(candidates).Identifier;
    }

    /// <summary>
    /// The four-cell collage shown on a Browse tile. Each cell is a thumbnail rather than the
    /// original picture, and the chosen list is cached per collection: the tile used to re-list
    /// every folder on each visit and hand four full-size originals to four small cells.
    /// </summary>
    private async Task<List<string>> ResolveCollectionPreviewAsync(WallpaperCollection collection, CancellationToken ct = default)
    {
        if (collection.Folders == null || !collection.Folders.Any())
        {
            return new List<string>();
        }

        var signature = BuildFolderSignature(collection);
        if (_previewCache.TryGetValue(collection.Id, out var cached) &&
            string.Equals(cached.FolderSignature, signature, StringComparison.Ordinal) &&
            DateTime.UtcNow - cached.ResolvedUtc < PreviewCacheLifetime)
        {
            return cached.ThumbnailPaths.ToList();
        }

        var candidates = await CollectPreviewCandidatesAsync(collection, ct);
        if (candidates.Count == 0)
        {
            _previewCache.TryRemove(collection.Id, out _);
            return new List<string>();
        }

        var chosen = candidates
            .OrderBy(_ => Random.Shared.Next())
            .Take(Math.Min(PreviewCollageCount, candidates.Count))
            .ToList();

        var thumbnails = new List<string>(chosen.Count);
        foreach (var candidate in chosen)
        {
            if (ct.IsCancellationRequested)
                break;

            var thumbnailPath = await _thumbnailService.GetOrCreateThumbnailAsync(candidate.Folder, candidate.Identifier, ct);
            if (!string.IsNullOrEmpty(thumbnailPath))
                thumbnails.Add(thumbnailPath);
        }

        if (thumbnails.Count == 0)
            return new List<string>();

        _previewCache[collection.Id] = new PreviewCacheEntry(signature, DateTime.UtcNow, thumbnails);
        return thumbnails;
    }

    /// <summary>
    /// Every picture the collection can offer right now — local folder contents plus the pictures
    /// the cache manager already holds — paired with the folder the thumbnail cache keys them by.
    /// </summary>
    private async Task<List<(string Identifier, FolderSource Folder)>> CollectPreviewCandidatesAsync(
        WallpaperCollection collection,
        CancellationToken ct)
    {
        var candidates = new List<(string Identifier, FolderSource Folder)>();

        // A collection with no folders has nothing to show, whatever the cache directory happens
        // to hold from an older configuration of it.
        if (collection.Folders == null || !collection.Folders.Any())
            return candidates;

        var localProvider = _providerResolver.ResolveLocal();

        foreach (var folder in collection.Folders ?? Enumerable.Empty<FolderSource>())
        {
            if (ct.IsCancellationRequested)
                break;

            if (folder.Type != StorageType.Local || localProvider == null)
                continue;

            var files = await localProvider.ListImageIdentifiersAsync(folder, ct);
            candidates.AddRange(files.Select(file => (file, folder)));
        }

        var cachedFiles = await _cacheManager.GetCachedImagesAsync(collection.Id);
        if (cachedFiles != null && cachedFiles.Any())
        {
            var cacheFolder = CreateCollectionCacheFolder(collection);
            candidates.AddRange(cachedFiles.Select(file => (file, cacheFolder)));
        }

        return candidates;
    }

    /// <summary>
    /// A stand-in folder for the collection's downloaded cache files. The thumbnail cache is keyed
    /// by folder, and the local provider opens a cache file by its path, so this is all the service
    /// needs to scale one down like any other local picture.
    /// </summary>
    private static FolderSource CreateCollectionCacheFolder(WallpaperCollection collection) => new()
    {
        Id = $"preview-cache:{collection.Id}",
        Name = collection.Name,
        Type = StorageType.Local
    };

    /// <summary>
    /// Identifies the folder set a collage was chosen from, so adding, removing or repointing a
    /// folder resolves the tile again instead of serving pictures from the old one.
    /// </summary>
    private static string BuildFolderSignature(WallpaperCollection collection)
    {
        var folders = collection.Folders ?? new List<FolderSource>();
        return string.Join("|", folders.Select(f => $"{f.Id}:{f.Type}:{f.PathOrUrl}"));
    }

    private sealed record PreviewCacheEntry(string FolderSignature, DateTime ResolvedUtc, IReadOnlyList<string> ThumbnailPaths);

    private async Task ApplyNowAsync(WallpaperCollection? collection)
    {
        if (collection == null) return;
        await RunBusyAsync(async () =>
        {
            await EnsureRequiredPermissionsAsync();
            var selectedImage = await ResolveRandomPreviewImageAsync(collection);
            if (!string.IsNullOrEmpty(selectedImage))
            {
                var outcome = await _wallpaperActions.ApplyCollectionImageAsync(collection, selectedImage);
                if (outcome == WallpaperApplyOutcome.Applied)
                    await _dialogs.DisplayAlertAsync("Wallpaper Refreshed", $"Successfully applied new wallpaper from '{collection.Name}' to your device!", "OK");
                else
                    await _dialogs.DisplayAlertAsync("Wallpaper Not Applied", $"The picture from '{collection.Name}' could not be set on this device.", "OK");
            }
            else
            {
                await _dialogs.DisplayAlertAsync("No Images Found", $"No images found in '{collection.Name}'. Make sure local or cloud folders contain images.", "OK");
            }
        }, ex => _dialogs.DisplayAlertAsync("Apply Error", ex.Message, "OK"));
    }

    private async Task AddCollectionAsync()
    {
        var newId = Guid.NewGuid().ToString();
        await ShellHelper.GoToAsync($"CollectionDetailPage?id={newId}");
    }

    private async Task OpenGalleryAsync(WallpaperCollection? collection)
    {
        if (collection == null) return;
        await ShellHelper.GoToAsync($"CollectionGalleryPage?collectionId={collection.Id}");
    }

    public async Task ToggleCollectionAsync(WallpaperCollection? collection, bool? newState = null)
    {
        if (collection == null) return;

        bool targetState = newState ?? !collection.IsEnabled;

        if (targetState)
        {
            await EnsureRequiredPermissionsAsync();

            collection.IsEnabled = true;
            await _scheduler.SaveCollectionAsync(collection);
            _logger.LogInformation("Collection enabled — name: {Name}", collection.Name);

            _rotationLauncher.StartIfNeeded();

            _ = Task.Run(async () => await _cacheManager.PreCacheCollectionAsync(collection, 10));

            var selectedImage = await ResolveRandomPreviewImageAsync(collection);
            if (!string.IsNullOrEmpty(selectedImage))
            {
                var outcome = await _wallpaperActions.ApplyCollectionImageAsync(collection, selectedImage);
                if (outcome == WallpaperApplyOutcome.Applied)
                    await _dialogs.DisplayAlertAsync("Collection Enabled", $"'{collection.Name}' is now active! Applied initial wallpaper to device.", "OK");
                else
                    await _dialogs.DisplayAlertAsync("Collection Enabled", $"'{collection.Name}' is now active, but no wallpaper could be set on this device.", "OK");
            }
            else
            {
                await _dialogs.DisplayAlertAsync("Collection Enabled", $"'{collection.Name}' is active! Add images to your collection folders to start rotating wallpapers.", "OK");
            }
        }
        else
        {
            collection.IsEnabled = false;
            await _scheduler.SaveCollectionAsync(collection);
            _logger.LogInformation("Collection disabled — name: {Name}", collection.Name);
        }

        await LoadCollectionsAsync();
    }

    /// <summary>
    /// Entry point for the rotation row's switch. The switch is bound OneWay to IsEnabled, so
    /// rebuilding the list re-raises Toggled with the value the item already holds; ignoring those
    /// echoes is the switch's decision logic and belongs here, not in the page's event handler.
    /// </summary>
    public async Task ToggleCollectionFromSwitchAsync(WallpaperCollection? collection, bool newState)
    {
        if (collection == null || collection.IsEnabled == newState)
            return;

        await ToggleCollectionAsync(collection, newState);
    }

    private async Task DeleteCollectionAsync(WallpaperCollection? collection)
    {
        if (collection == null) return;
        await _scheduler.DeleteCollectionAsync(collection.Id);
        _previewCache.TryRemove(collection.Id, out _);
        _logger.LogInformation("Collection deleted — name: {Name}", collection.Name);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Collections.Remove(collection);
        });

        // Browse caches its list; a collection deleted from the Rotation tab must not stay on it.
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The overflow menu on a rotation row. The sheet, the delete confirmation and the action it
    /// maps to used to live in RotationPage's code-behind; keeping them here means the page only
    /// forwards the tap, and the page and its view model cannot disagree about what "Delete
    /// collection" does.
    /// </summary>
    private async Task ShowCollectionActionsAsync(WallpaperCollection? collection)
    {
        if (collection == null) return;

        string? action = await _dialogs.DisplayActionSheetAsync(
            collection.Name,
            "Cancel",
            null,
            "Apply now",
            "Open pictures",
            "Delete collection");

        switch (action)
        {
            case "Apply now":
                await ApplyNowAsync(collection);
                break;

            case "Open pictures":
                await OpenGalleryAsync(collection);
                break;

            case "Delete collection":
                bool confirmed = await _dialogs.DisplayAlertAsync(
                    "Delete Collection",
                    $"Delete '{collection.Name}'? The pictures themselves are not touched.",
                    "Delete",
                    "Cancel");
                if (confirmed)
                    await DeleteCollectionAsync(collection);
                break;
        }
    }
}
