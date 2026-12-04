using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.Services;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Imaging;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Security;
using Screen_Painter.Services.Storage;
using Screen_Painter.Services.Wallpaper;
using Screen_Painter.Views;

namespace Screen_Painter.ViewModels;

/// <summary>Editor for one collection: triggers, schedule days, folders and framing.</summary>
public class CollectionDetailViewModel : BaseViewModel, IQueryAttributable
{
    private readonly ICollectionScheduler _scheduler;
    private readonly ISecureStorageService _secureStorage;
    private readonly ICloudAccountService _cloudAccountService;
    private readonly ICacheManager _cacheManager;
    private readonly IStorageProviderResolver _providerResolver;
    private readonly IWallpaperActionService _wallpaperActions;
    private readonly IDialogService _dialogs;
    private readonly ILocalFolderPicker _localFolderPicker;
    private readonly IPermissionService _permissions;
    private readonly IBackgroundRotationLauncher _rotationLauncher;

    private string _collectionId = string.Empty;
    private WallpaperCollection _currentCollection = new();
    private bool _hasSavedCloudAccounts = false;
    private string _folderSelectionStatusMessage = string.Empty;
    private string _folderAccessNotice = string.Empty;

    public string CollectionId
    {
        get => _collectionId;
        set => SetProperty(ref _collectionId, value);
    }

    public WallpaperCollection CurrentCollection
    {
        get => _currentCollection;
        set
        {
            if (SetProperty(ref _currentCollection, value))
            {
                OnPropertyChanged(nameof(IsTimerEnabled));
                OnPropertyChanged(nameof(IsScreenAwakeEnabled));
                OnPropertyChanged(nameof(IsOnRevealEnabled));
                OnPropertyChanged(nameof(IsOnHideEnabled));
                OnPropertyChanged(nameof(IsTimerVisible));
                OnPropertyChanged(nameof(IsAutoFramingEnabled));
                OnPropertyChanged(nameof(IsAvoidRecentRepeatsEnabled));
            }
        }
    }

    public bool IsTimerVisible => CurrentCollection?.IsTimerEnabled == true;

    public bool IsAutoFramingEnabled
    {
        get => CurrentCollection?.AutoFramingEnabled == true;
        set
        {
            if (CurrentCollection == null || CurrentCollection.AutoFramingEnabled == value)
                return;

            CurrentCollection.AutoFramingEnabled = value;
            OnPropertyChanged();
            // Saved on flip: the switch sits outside the form, so leaving without Save must not lose it.
            _ = SaveSettingAsync("CollectionDetail AutoFraming Save Error");
        }
    }

    public bool IsAutoFramingSupported => AppConstants.IsAutoFramingSupported;

    public bool IsAvoidRecentRepeatsEnabled
    {
        get => CurrentCollection?.AvoidRecentRepeats == true;
        set
        {
            if (CurrentCollection == null || CurrentCollection.AvoidRecentRepeats == value)
                return;

            CurrentCollection.AvoidRecentRepeats = value;
            OnPropertyChanged();
            _ = SaveSettingAsync("CollectionDetail Repeat Prevention Save Error");
        }
    }

    public bool HasSavedCloudAccounts
    {
        get => _hasSavedCloudAccounts;
        set => SetProperty(ref _hasSavedCloudAccounts, value);
    }

    public string FolderSelectionStatusMessage
    {
        get => _folderSelectionStatusMessage;
        set
        {
            if (SetProperty(ref _folderSelectionStatusMessage, value))
            {
                OnPropertyChanged(nameof(IsFolderStatusVisible));
            }
        }
    }

    public bool IsFolderStatusVisible => !string.IsNullOrEmpty(FolderSelectionStatusMessage);

    public string FolderAccessNotice
    {
        get => _folderAccessNotice;
        private set
        {
            if (SetProperty(ref _folderAccessNotice, value))
            {
                OnPropertyChanged(nameof(IsFolderAccessNoticeVisible));
            }
        }
    }

    public bool IsFolderAccessNoticeVisible => !string.IsNullOrEmpty(FolderAccessNotice);

    public ObservableCollection<FolderSource> FolderSources { get; } = new();

    public TargetScreen[] TargetScreens { get; } = Enum.GetValues<TargetScreen>();

    public bool IsTimerEnabled
    {
        get => CurrentCollection.IsTimerEnabled;
        set
        {
            if (CurrentCollection.IsTimerEnabled != value)
            {
                CurrentCollection.IsTimerEnabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsTimerVisible));
            }
        }
    }

    public bool IsScreenAwakeEnabled
    {
        get => CurrentCollection.IsScreenAwakeEnabled;
        set
        {
            if (CurrentCollection.IsScreenAwakeEnabled != value)
            {
                CurrentCollection.IsScreenAwakeEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsOnRevealEnabled
    {
        get => CurrentCollection.OnVisibleMode == OnVisibleMode.Reveal;
        set
        {
            // Both switches drive one mode. Ignoring an unchanged value stops the sibling switch's
            // echo (after the notification below) from resetting the mode to None.
            if ((CurrentCollection.OnVisibleMode == OnVisibleMode.Reveal) == value)
                return;

            CurrentCollection.OnVisibleMode = value ? OnVisibleMode.Reveal : OnVisibleMode.None;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOnHideEnabled));
        }
    }

    public bool IsOnHideEnabled
    {
        get => CurrentCollection.OnVisibleMode == OnVisibleMode.Hide;
        set
        {
            // Same sibling-echo guard as IsOnRevealEnabled.
            if ((CurrentCollection.OnVisibleMode == OnVisibleMode.Hide) == value)
                return;

            CurrentCollection.OnVisibleMode = value ? OnVisibleMode.Hide : OnVisibleMode.None;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOnRevealEnabled));
        }
    }

    public bool IsSundaySelected { get => IsDaySelected(DayOfWeek.Sunday); set => SetDay(DayOfWeek.Sunday, value); }
    public bool IsMondaySelected { get => IsDaySelected(DayOfWeek.Monday); set => SetDay(DayOfWeek.Monday, value); }
    public bool IsTuesdaySelected { get => IsDaySelected(DayOfWeek.Tuesday); set => SetDay(DayOfWeek.Tuesday, value); }
    public bool IsWednesdaySelected { get => IsDaySelected(DayOfWeek.Wednesday); set => SetDay(DayOfWeek.Wednesday, value); }
    public bool IsThursdaySelected { get => IsDaySelected(DayOfWeek.Thursday); set => SetDay(DayOfWeek.Thursday, value); }
    public bool IsFridaySelected { get => IsDaySelected(DayOfWeek.Friday); set => SetDay(DayOfWeek.Friday, value); }
    public bool IsSaturdaySelected { get => IsDaySelected(DayOfWeek.Saturday); set => SetDay(DayOfWeek.Saturday, value); }

    public IReadOnlyList<WeekdayChip> Days { get; }

    public ICommand SaveCommand { get; }
    public ICommand ReapplyNowCommand { get; }

    public ICommand PickLocalFolderCommand { get; }

    public ICommand RepickFolderCommand { get; }

    public ICommand AddSavedCloudAccountCommand { get; }
    public ICommand GoToSettingsCommand { get; }
    public ICommand RemoveFolderCommand { get; }

    public ICommand ToggleDayCommand { get; }

    public ICommand EditFramingCommand { get; }
    public ICommand BrowsePicturesCommand { get; }

    public CollectionDetailViewModel(
        ICollectionScheduler scheduler,
        ISecureStorageService secureStorage,
        ICloudAccountService cloudAccountService,
        ICacheManager cacheManager,
        IStorageProviderResolver providerResolver,
        IWallpaperActionService wallpaperActions,
        ILocalFolderPicker localFolderPicker,
        IPermissionService permissions,
        IDialogService? dialogService = null,
        IBackgroundRotationLauncher? rotationLauncher = null)
    {
        _scheduler = scheduler;
        _secureStorage = secureStorage;
        _cloudAccountService = cloudAccountService;
        _cacheManager = cacheManager;
        _providerResolver = providerResolver;
        _wallpaperActions = wallpaperActions;
        _localFolderPicker = localFolderPicker;
        _permissions = permissions;
        _dialogs = dialogService ?? new ShellDialogService();
        _rotationLauncher = rotationLauncher ?? new BackgroundRotationLauncher();
        Title = "Edit Collection";

        Days = new List<WeekdayChip>
        {
            new(DayOfWeek.Sunday, "S", IsDaySelected, day => SetDay(day, !IsDaySelected(day))),
            new(DayOfWeek.Monday, "M", IsDaySelected, day => SetDay(day, !IsDaySelected(day))),
            new(DayOfWeek.Tuesday, "T", IsDaySelected, day => SetDay(day, !IsDaySelected(day))),
            new(DayOfWeek.Wednesday, "W", IsDaySelected, day => SetDay(day, !IsDaySelected(day))),
            new(DayOfWeek.Thursday, "T", IsDaySelected, day => SetDay(day, !IsDaySelected(day))),
            new(DayOfWeek.Friday, "F", IsDaySelected, day => SetDay(day, !IsDaySelected(day))),
            new(DayOfWeek.Saturday, "S", IsDaySelected, day => SetDay(day, !IsDaySelected(day)))
        };

        SaveCommand = new AsyncCommand(async () => await SaveAsync());
        ReapplyNowCommand = new AsyncCommand(async () => await ReapplyNowAsync());
        PickLocalFolderCommand = new AsyncCommand(async () => await PickLocalFolderAsync());
        RepickFolderCommand = new AsyncCommand<FolderSource>(async folder => { await RepickFolderAsync(folder); });
        AddSavedCloudAccountCommand = new AsyncCommand(async () => await AddSavedCloudAccountAsync());
        GoToSettingsCommand = new AsyncCommand(async () => await GoToSettingsAsync());
        RemoveFolderCommand = new AsyncCommand<FolderSource>(async (f) => await RemoveFolderAsync(f));
        ToggleDayCommand = new AsyncCommand<object>(parameter =>
        {
            if (parameter is string name && Enum.TryParse<DayOfWeek>(name, out var day))
            {
                SetDay(day, !IsDaySelected(day));
            }
            return Task.CompletedTask;
        });
        EditFramingCommand = new AsyncCommand(async () => await EditFramingAsync());
        BrowsePicturesCommand = new AsyncCommand(async () => await BrowsePicturesAsync());
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query.TryGetValue("id", out var idObj) && idObj is string id && id != _collectionId)
        {
            _collectionId = id;
            _ = MainThread.InvokeOnMainThreadAsync(async () =>
            {
                try
                {
                    await LoadCollectionAsync(id);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[CollectionDetail Load Error]: {ex}");
                }
            });
        }

        if (query.TryGetValue("SelectedFolderSource", out var folderObj) && folderObj is FolderSource folder)
        {
            if (folder != null)
            {
                var existing = FolderSources.FirstOrDefault(f => string.Equals(f.PathOrUrl, folder.PathOrUrl, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    FolderSources.Add(folder);
                    CurrentCollection.Folders = FolderSources.ToList();
                    _ = SaveCollectionSafeAsync();

                    FolderSelectionStatusMessage = $"✓ Cloud Folder Added: {folder.Name}";
                }
                else if (!string.Equals(existing.EncryptedUsername, folder.EncryptedUsername, StringComparison.Ordinal) ||
                         !string.Equals(existing.EncryptedPasswordOrToken, folder.EncryptedPasswordOrToken, StringComparison.Ordinal))
                {
                    // Same path re-picked with new credentials: refresh them, or downloads keep
                    // failing with HTTP 401 on the old ones.
                    existing.EncryptedUsername = folder.EncryptedUsername;
                    existing.EncryptedPasswordOrToken = folder.EncryptedPasswordOrToken;
                    existing.Type = folder.Type;
                    CurrentCollection.Folders = FolderSources.ToList();
                    _ = SaveCollectionSafeAsync();

                    FolderSelectionStatusMessage = $"✓ Cloud Folder Updated: {existing.Name}";
                }
            }
        }
    }

    /// <summary>
    /// Autosave for switch flips and folder edits. Skipped until the first explicit save, so a
    /// half-edited new collection (already enabled, never trigger-checked by SaveAsync) is not persisted.
    /// </summary>
    private async Task SaveCollectionSafeAsync()
    {
        if (_isNew)
        {
            System.Diagnostics.Debug.WriteLine("[CollectionDetail] Autosave skipped — the collection has not been saved yet");
            return;
        }

        try
        {
            await _scheduler.SaveCollectionAsync(CurrentCollection);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CollectionDetail Save Error]: {ex}");
        }
    }

    private void SetDay(DayOfWeek day, bool value) { ToggleDay(day, value); RefreshDayProperties(); }

    private bool IsDaySelected(DayOfWeek day)
    {
        return CurrentCollection.ScheduleDays != null && CurrentCollection.ScheduleDays.Contains(day);
    }

    private void ToggleDay(DayOfWeek day, bool isSelected)
    {
        CurrentCollection.ScheduleDays ??= new List<DayOfWeek>();
        if (isSelected)
        {
            if (!CurrentCollection.ScheduleDays.Contains(day))
                CurrentCollection.ScheduleDays.Add(day);
        }
        else
        {
            CurrentCollection.ScheduleDays.Remove(day);
        }
    }

    public async Task CheckCloudAccountsStatusAsync()
    {
        var accounts = await _cloudAccountService.GetAllAccountsAsync();
        HasSavedCloudAccounts = accounts.Any();
    }

    private bool _isNew;

    private async Task LoadCollectionAsync(string id)
    {
        await CheckCloudAccountsStatusAsync();

        var list = await _scheduler.GetAllCollectionsAsync();
        var match = list.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        _isNew = match == null;
        if (match != null)
        {
            CurrentCollection = match;
        }
        else
        {
            CurrentCollection = new WallpaperCollection
            {
                Id = id,
                Name = "My Collection",
                IsEnabled = true,
                Target = TargetScreen.Both,
                IsTimerEnabled = true,
                IsScreenAwakeEnabled = false,
                OnVisibleMode = OnVisibleMode.None,
                TriggersMigrated = true,
                TimerIntervalMinutes = 15,
                IsScheduleEnabled = false,
                ScheduleDays = new List<DayOfWeek>(),
                Folders = new List<FolderSource>(),
                // New collections start from the Settings → Smart Auto-Framing default.
                AutoFramingEnabled = Microsoft.Maui.Storage.Preferences.Default.Get(
                    AppConstants.AutoFramingPreferenceKey, AppConstants.AutoFramingEnabledByDefault)
            };
        }

        FolderSources.Clear();
        foreach (var folder in CurrentCollection.Folders)
        {
            // Pre-SAF folders keep their plain path (dropping them would lose pictures) and are
            // flagged for a one-time re-pick.
            folder.NeedsAccessRepick = folder.Type == StorageType.Local &&
                                       LocalFolderAccess.NeedsFolderAccessRepick(folder.PathOrUrl);
            FolderSources.Add(folder);
        }

        UpdateFolderAccessNotice();

        RefreshDayProperties();
        OnPropertyChanged(nameof(IsTimerEnabled));
        OnPropertyChanged(nameof(IsScreenAwakeEnabled));
        OnPropertyChanged(nameof(IsOnRevealEnabled));
        OnPropertyChanged(nameof(IsOnHideEnabled));
        OnPropertyChanged(nameof(IsTimerVisible));
        OnPropertyChanged(nameof(IsAutoFramingEnabled));
        OnPropertyChanged(nameof(IsAvoidRecentRepeatsEnabled));

        await PromptForLegacyFolderAccessAsync();
    }

    private async Task SaveSettingAsync(string errorLabel)
    {
        try
        {
            await SaveCollectionSafeAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[{errorLabel}]: {ex.Message}");
        }
    }

    private void RefreshDayProperties()
    {
        foreach (DayOfWeek day in Enum.GetValues(typeof(DayOfWeek)))
        {
            OnPropertyChanged($"Is{day}Selected");
        }

        foreach (var chip in Days)
        {
            chip.RefreshSelection();
        }
    }

    /// <summary>
    /// The framing editor saves straight to storage; re-fetch so this page's stale copy never
    /// overwrites it.
    /// </summary>
    private async Task RefreshFramingFromStoreAsync()
    {
        try
        {
            var latest = await _scheduler.GetCollectionByIdAsync(CurrentCollection.Id);
            if (latest?.FramingConfig != null)
            {
                CurrentCollection.FramingConfig = latest.FramingConfig;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RefreshFraming Error]: {ex}");
        }
    }

    private async Task SaveAsync()
    {
        if (!CurrentCollection.IsTimerEnabled && !CurrentCollection.IsScreenAwakeEnabled && CurrentCollection.OnVisibleMode == OnVisibleMode.None)
        {
            await _dialogs.DisplayAlertAsync(
                "Enable a Trigger",
                "Enable at least one trigger: Timer, Screen Wake, or On Reveal / On Hide.",
                "OK");
            return;
        }

        if (CurrentCollection.TimerIntervalMinutes < 1)
            CurrentCollection.TimerIntervalMinutes = 1;

        CurrentCollection.TriggersMigrated = true;
        CurrentCollection.Folders = FolderSources.ToList();
        await RefreshFramingFromStoreAsync();
        await _scheduler.SaveCollectionAsync(CurrentCollection);
        _isNew = false;
        if (CurrentCollection.IsEnabled)
            _rotationLauncher.StartIfNeeded();
        var collectionToCache = CurrentCollection;
        _cacheManager.ResetBackoff(collectionToCache.Id);
        if (collectionToCache.IsEnabled &&
            collectionToCache.Folders.Any(f => f.IsActive && f.Type != StorageType.Local))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _cacheManager.PreCacheCollectionAsync(collectionToCache);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[PreCache Error]: {ex}");
                }
            });
        }
        await ShellHelper.GoToAsync("..");
    }

    /// <summary>
    /// Saves the collection (the rotation can only use it once it is on disk) and applies one picture
    /// now: a random file from the first non-empty local folder, otherwise the next cached cloud image.
    /// </summary>
    private async Task ReapplyNowAsync()
    {
        await RunBusyAsync(async () =>
        {
            if (CurrentCollection.TimerIntervalMinutes < 1)
                CurrentCollection.TimerIntervalMinutes = 1;

            CurrentCollection.Folders = FolderSources.ToList();
            await RefreshFramingFromStoreAsync();
            await _scheduler.SaveCollectionAsync(CurrentCollection);
            _isNew = false;
            if (CurrentCollection.IsEnabled)
                _rotationLauncher.StartIfNeeded();
            _cacheManager.ResetBackoff(CurrentCollection.Id);

            string? selectedImage = null;
            bool usedCloudCache = false;

            foreach (var folder in CurrentCollection.Folders.Where(f => f.IsActive))
            {
                var provider = _providerResolver.Resolve(folder.Type);
                if (provider != null)
                {
                    if (folder.Type == StorageType.Local)
                    {
                        var files = await provider.ListImageIdentifiersAsync(folder);
                        if (files.Any())
                        {
                            selectedImage = RandomImagePicker.Pick(files);
                            break;
                        }
                    }
                    else
                    {
                        var cached = await _cacheManager.PopNextCachedImageAsync(CurrentCollection);
                        if (string.IsNullOrEmpty(cached))
                        {
                            await _cacheManager.PreCacheCollectionAsync(CurrentCollection, 1);
                            cached = await _cacheManager.PopNextCachedImageAsync(CurrentCollection);
                        }
                        if (!string.IsNullOrEmpty(cached))
                        {
                            selectedImage = cached;
                            usedCloudCache = true;
                            break;
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(selectedImage))
            {
                var outcome = await _wallpaperActions.ApplyCollectionImageAsync(CurrentCollection, selectedImage);
                if (outcome == WallpaperApplyOutcome.Applied)
                {
                    if (usedCloudCache)
                        await _cacheManager.OnCachedImageAppliedAsync(CurrentCollection, selectedImage);
                    await _dialogs.DisplayAlertAsync("Wallpaper Refreshed", $"Applied new wallpaper from '{CurrentCollection.Name}' to your device!", "OK");
                }
                else
                    await _dialogs.DisplayAlertAsync("Wallpaper Not Applied", $"The picture from '{CurrentCollection.Name}' could not be set on this device.", "OK");
            }
            else
            {
                await _dialogs.DisplayAlertAsync("No Images Found", "No images found in configured folders to apply.", "OK");
            }
        }, ex => _dialogs.DisplayAlertAsync("Re-apply Error", ex.Message, "OK"));
    }

    /// <summary>
    /// The system picker returns a persistable tree URI, so the collection stores the grant itself
    /// rather than a path scoped storage may not expose.
    /// </summary>
    private async Task PickLocalFolderAsync()
    {
        var result = await _localFolderPicker.PickFolderAsync();
        if (!result.IsSuccessful || string.IsNullOrEmpty(result.Uri))
        {
            if (!string.IsNullOrEmpty(result.ErrorMessage))
                await _dialogs.DisplayAlertAsync("Folder Not Added", result.ErrorMessage!, "OK");
            return;
        }

        await AddLocalFolderAsync(result);
    }

    private async Task AddLocalFolderAsync(LocalFolderPickResult pick)
    {
        var uri = LocalFolderAccess.NormalizeIdentifier(pick.Uri);
        if (string.IsNullOrEmpty(uri))
            return;

        // Compare normalized ids: the same tree can arrive with or without a trailing separator.
        if (FolderSources.Any(f => f.Type == StorageType.Local &&
                                   string.Equals(LocalFolderAccess.NormalizeIdentifier(f.PathOrUrl), uri, StringComparison.OrdinalIgnoreCase)))
        {
            FolderSelectionStatusMessage = "That folder is already in this collection.";
            return;
        }

        var folder = new FolderSource
        {
            Name = string.IsNullOrWhiteSpace(pick.DisplayName) ? "Local Folder" : pick.DisplayName!.Trim(),
            PathOrUrl = uri,
            Type = StorageType.Local
        };
        FolderSources.Add(folder);
        CurrentCollection.Folders = FolderSources.ToList();
        await SaveCollectionSafeAsync();

        System.Diagnostics.Debug.WriteLine($"[CollectionDetail] Local folder added: {folder.Name}");

        FolderSelectionStatusMessage = $"✓ Local Folder Added: {folder.Name}";
        UpdateFolderAccessNotice();
    }

    /// <summary>
    /// Replaces a legacy folder's absolute path with a picked tree URI. Returns false on cancel so
    /// the migration loop can stop.
    /// </summary>
    private async Task<bool> RepickFolderAsync(FolderSource? folder)
    {
        if (folder == null || folder.Type != StorageType.Local)
            return false;

        var result = await _localFolderPicker.PickFolderAsync();
        if (!result.IsSuccessful || string.IsNullOrEmpty(result.Uri))
        {
            if (!string.IsNullOrEmpty(result.ErrorMessage))
                await _dialogs.DisplayAlertAsync("Folder Access Not Updated", result.ErrorMessage!, "OK");
            return false;
        }

        folder.PathOrUrl = LocalFolderAccess.NormalizeIdentifier(result.Uri);
        if (!string.IsNullOrWhiteSpace(result.DisplayName))
            folder.Name = result.DisplayName!.Trim();
        folder.NeedsAccessRepick = false;

        // FolderSource is not observable; re-inserting it makes BindableLayout redraw name and path.
        int index = FolderSources.IndexOf(folder);
        if (index >= 0)
        {
            FolderSources.RemoveAt(index);
            FolderSources.Insert(index, folder);
        }

        CurrentCollection.Folders = FolderSources.ToList();
        await SaveCollectionSafeAsync();

        FolderSelectionStatusMessage = $"✓ Folder access updated: {folder.Name}";
        UpdateFolderAccessNotice();
        return true;
    }

    /// <summary>
    /// One-time prompt for pre-SAF folders: a legacy path cannot become a permission, so the user
    /// re-picks it. The folder is kept either way, with media read access as the fallback.
    /// </summary>
    private async Task PromptForLegacyFolderAccessAsync()
    {
        UpdateFolderAccessNotice();

        var legacyFolders = FolderSources
            .Where(f => f.Type == StorageType.Local && f.NeedsAccessRepick)
            .ToList();
        if (legacyFolders.Count == 0)
            return;

        var promptedKey = $"folderAccessRepickPrompted:{CurrentCollection.Id}";
        if (Microsoft.Maui.Storage.Preferences.Default.Get(promptedKey, false))
            return;

        // Marked before the dialog so "Later" does not bring it back on every visit; the per-folder
        // Re-pick button remains.
        Microsoft.Maui.Storage.Preferences.Default.Set(promptedKey, true);

        var names = string.Join(", ", legacyFolders.Select(f => $"'{f.Name}'"));
        bool repick = await _dialogs.DisplayAlertAsync(
            "Update Folder Access",
            $"Android now grants folder access through its own picker, so Screen Painter must be allowed to read {names} again. The folder stays in this collection either way — re-pick it now, or choose Later to keep the old path and allow photo access until you do.",
            "Re-pick Now",
            "Later");

        if (!repick)
        {
            await EnsureLegacyMediaAccessAsync();
            return;
        }

        foreach (var folder in legacyFolders)
        {
            if (!folder.NeedsAccessRepick)
                continue;

            if (!await RepickFolderAsync(folder))
                break;
        }

        // A cancelled re-pick leaves the old path, which still needs media read permission.
        if (FolderSources.Any(f => f.Type == StorageType.Local && f.NeedsAccessRepick))
            await EnsureLegacyMediaAccessAsync();
    }

    private async Task EnsureLegacyMediaAccessAsync()
    {
        try
        {
            await _permissions.EnsureLegacyMediaAccessAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CollectionDetail Legacy Media Access Error]: {ex.Message}");
        }
    }

    private void UpdateFolderAccessNotice()
    {
        var legacyFolders = FolderSources
            .Where(f => f.Type == StorageType.Local && f.NeedsAccessRepick)
            .ToList();

        FolderAccessNotice = legacyFolders.Count switch
        {
            0 => string.Empty,
            1 => $"'{legacyFolders[0].Name}' was added before Android's folder picker. Re-pick it once so Screen Painter can keep reading it.",
            _ => $"{legacyFolders.Count} folders were added before Android's folder picker. Re-pick each one so Screen Painter can keep reading them."
        };
    }

    private async Task AddSavedCloudAccountAsync()
    {
        var accounts = await _cloudAccountService.GetAllAccountsAsync();
        if (!accounts.Any())
        {
            await GoToSettingsAsync();
            return;
        }

        // Labels include a short id: same-named accounts would otherwise be ambiguous in the lookup below.
        string[] names = accounts.Select(CloudAccountResolver.DescribeForSelection).ToArray();
        string? choice = await _dialogs.DisplayActionSheetAsync("Select Saved Cloud Account", "Cancel", null, names);
        if (string.IsNullOrEmpty(choice) || choice == "Cancel") return;

        var selected = accounts.FirstOrDefault(a => CloudAccountResolver.DescribeForSelection(a) == choice);
        if (selected == null) return;

        // Only the id travels; the picker re-reads the record so edited credentials are used.
        await ShellHelper.GoToAsync($"CloudFolderPickerPage?accountId={Uri.EscapeDataString(selected.Id)}");
    }

    /// <summary>Settings is a tab root, so switch to it rather than pushing a second copy.</summary>
    private async Task GoToSettingsAsync()
    {
        await ShellHelper.GoToAsync("//settings");
    }

    private async Task RemoveFolderAsync(FolderSource? folder)
    {
        if (folder == null) return;
        try
        {
            FolderSources.Remove(folder);
            CurrentCollection.Folders = FolderSources.ToList();
            await SaveCollectionSafeAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RemoveFolder Error]: {ex}");
        }
    }

    private async Task EditFramingAsync()
    {
        await ShellHelper.GoToAsync(Routes.ImageEditor(CurrentCollection.Id));
    }

    private async Task BrowsePicturesAsync()
    {
        await ShellHelper.GoToAsync($"CollectionGalleryPage?collectionId={CurrentCollection.Id}");
    }
}

/// <summary>
/// One weekday chip. Selection is read live from the collection, so no second copy of the day
/// state needs syncing.
/// </summary>
public sealed class WeekdayChip : BaseViewModel
{
    private readonly Func<DayOfWeek, bool> _isSelected;
    private readonly Action<DayOfWeek> _toggle;

    public WeekdayChip(
        DayOfWeek day,
        string label,
        Func<DayOfWeek, bool> isSelected,
        Action<DayOfWeek> toggle)
    {
        Day = day;
        Label = label;
        _isSelected = isSelected;
        _toggle = toggle;
        ToggleCommand = new Command(() =>
        {
            _toggle(Day);
            OnPropertyChanged(nameof(IsSelected));
        });
    }

    public DayOfWeek Day { get; }

    public string Label { get; }

    public bool IsSelected => _isSelected(Day);

    public ICommand ToggleCommand { get; }

    public void RefreshSelection() => OnPropertyChanged(nameof(IsSelected));
}
