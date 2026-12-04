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

/// <summary>
/// Shared by the Browse and Rotation tabs. Browse resolves a thumbnail collage per collection;
/// Rotation clears LoadPreviewImages to skip that folder scan.
/// </summary>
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

    public bool IsPageVisible { get; set; } = true;
    private readonly SemaphoreSlim _loadSemaphore = new(1, 1);
    private readonly ILogger<CollectionsViewModel> _logger;

    private const int PreviewCollageCount = 4;

    private static readonly TimeSpan PreviewCacheLifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, PreviewCacheEntry> _previewCache = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<WallpaperCollection> Collections { get; } = new();

    public bool LoadPreviewImages { get; set; } = true;

    public ICommand LoadCollectionsCommand { get; }
    public ICommand AddCollectionCommand { get; }
    public ICommand ToggleCollectionCommand { get; }
    public ICommand DeleteCollectionCommand { get; }
    public ICommand ApplyNowCommand { get; }
    public ICommand OpenGalleryCommand { get; }
    public ICommand ShowCollectionActionsCommand { get; }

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

    public Task EnsureRequiredPermissionsAsync() => _permissions.EnsureRequiredPermissionsAsync();

    public void CancelPreviewLoading()
    {
        _loadCts?.Cancel();
    }

    /// <summary>
    /// Shows the list at once, then fills collages in the background; overlapping calls are dropped.
    /// Collage paths are only set while IsPageVisible, since an image assigned after the Android
    /// activity is destroyed queues a decode for a dead activity.
    /// </summary>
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

                // The spinner covers the list refresh only, not the preview work that follows.
                IsRefreshing = false;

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
                                    // Activity already destroyed.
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

    /// <summary>Returns a full-size identifier; a thumbnail here would be applied as a tiny wallpaper.</summary>
    private async Task<string?> ResolveRandomPreviewImageAsync(WallpaperCollection collection, CancellationToken ct = default)
    {
        var candidates = await CollectPreviewCandidatesAsync(collection, ct);
        if (candidates.Count == 0)
            return null;

        return RandomImagePicker.Pick(candidates).Identifier;
    }

    /// <summary>
    /// Picks up to four random thumbnails for a Browse tile, cached per collection until its folder
    /// set changes or PreviewCacheLifetime expires, so revisiting Browse doesn't re-list every folder.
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
    /// Local folder contents plus already-downloaded cache files, each paired with the folder the
    /// thumbnail cache keys it by.
    /// </summary>
    private async Task<List<(string Identifier, FolderSource Folder)>> CollectPreviewCandidatesAsync(
        WallpaperCollection collection,
        CancellationToken ct)
    {
        var candidates = new List<(string Identifier, FolderSource Folder)>();

        // Leftover cache files from an older configuration must not show when no folders remain.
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
    /// Stand-in local folder for the collection's downloaded cache files, so the thumbnail service can
    /// key and scale them like any other local picture.
    /// </summary>
    private static FolderSource CreateCollectionCacheFolder(WallpaperCollection collection) => new()
    {
        Id = $"preview-cache:{collection.Id}",
        Name = collection.Name,
        Type = StorageType.Local
    };

    /// <summary>Changes whenever a folder is added, removed or repointed, invalidating the cached collage.</summary>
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

            _cacheManager.ResetBackoff(collection.Id);
            if (collection.Folders?.Any(f => f.IsActive && f.Type != StorageType.Local) == true)
            {
                _ = Task.Run(async () => await _cacheManager.PreCacheCollectionAsync(collection));
            }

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
    /// Ignores the echo Toggled event the OneWay-bound switch raises with its current value when the
    /// list is rebuilt.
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

        // Browse caches its list; a deletion from the Rotation tab must mark it stale.
        CollectionsChanged?.Invoke(this, EventArgs.Empty);
    }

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
