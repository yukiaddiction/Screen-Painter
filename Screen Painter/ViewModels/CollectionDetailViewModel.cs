using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Maui.Storage;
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

public class CollectionDetailViewModel : BaseViewModel, IQueryAttributable
{
    private readonly ICollectionScheduler _scheduler;
    private readonly ISecureStorageService _secureStorage;
    private readonly ICloudAccountService _cloudAccountService;
    private readonly ICacheManager _cacheManager;
    private readonly IStorageProviderResolver _providerResolver;
    private readonly IWallpaperActionService _wallpaperActions;
    private readonly IDialogService _dialogs;
    private readonly IFolderPicker _folderPicker;

    private string _collectionId = string.Empty;
    private WallpaperCollection _currentCollection = new();
    private bool _hasSavedCloudAccounts = false;
    private string _folderSelectionStatusMessage = string.Empty;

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
                // The framing switch projects this collection, so it has to be re-read as well.
                OnPropertyChanged(nameof(IsAutoFramingEnabled));
                OnPropertyChanged(nameof(IsAvoidRecentRepeatsEnabled));
            }
        }
    }

    public bool IsTimerVisible => CurrentCollection?.IsTimerEnabled == true;

    /// <summary>
    /// Per-collection smart auto-framing. Each wallpaper in this collection is analysed once for a
    /// face and the placement is adjusted for the device's real screen before applying. Manual
    /// per-image framing overrides always take priority over it.
    /// </summary>
    public bool IsAutoFramingEnabled
    {
        get => CurrentCollection?.AutoFramingEnabled == true;
        set
        {
            if (CurrentCollection == null || CurrentCollection.AutoFramingEnabled == value)
                return;

            CurrentCollection.AutoFramingEnabled = value;
            OnPropertyChanged();
            // Persisted the moment it is flipped: the switch is a single setting rather than part of
            // the form, so leaving the page without tapping Save must not silently lose it.
            _ = SaveSettingAsync("CollectionDetail AutoFraming Save Error");
        }
    }

    /// <summary>
    /// Face detection ships only in the Android build, so the switch is hidden elsewhere rather
    /// than offering a setting that could not do anything.
    /// </summary>
    public bool IsAutoFramingSupported => AppConstants.IsAutoFramingSupported;

    /// <summary>
    /// Per-collection recent-repeat prevention. A picture applied within the last few rotations or
    /// the last hour is passed over in favour of another one; a folder too small to satisfy the
    /// window falls back to its least recently shown picture instead of failing to rotate.
    /// </summary>
    public bool IsAvoidRecentRepeatsEnabled
    {
        get => CurrentCollection?.AvoidRecentRepeats == true;
        set
        {
            if (CurrentCollection == null || CurrentCollection.AvoidRecentRepeats == value)
                return;

            CurrentCollection.AvoidRecentRepeats = value;
            OnPropertyChanged();
            // Persisted the moment it is flipped, for the same reason as the framing switch: it is a
            // single setting rather than part of the form.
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
            // Both switches drive the one mode. Ignoring a value this property already has is what
            // stops the sibling switch — updated by the notification below — from echoing its old
            // value back and resetting the mode to None right after a choice was made.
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
            // See IsOnRevealEnabled: only this switch's own flag may change, and a value that is
            // already true for it must not overwrite the mode chosen by the sibling switch.
            if ((CurrentCollection.OnVisibleMode == OnVisibleMode.Hide) == value)
                return;

            CurrentCollection.OnVisibleMode = value ? OnVisibleMode.Hide : OnVisibleMode.None;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOnRevealEnabled));
        }
    }

    // Day of Week Toggles
    public bool IsSundaySelected { get => IsDaySelected(DayOfWeek.Sunday); set => SetDay(DayOfWeek.Sunday, value); }
    public bool IsMondaySelected { get => IsDaySelected(DayOfWeek.Monday); set => SetDay(DayOfWeek.Monday, value); }
    public bool IsTuesdaySelected { get => IsDaySelected(DayOfWeek.Tuesday); set => SetDay(DayOfWeek.Tuesday, value); }
    public bool IsWednesdaySelected { get => IsDaySelected(DayOfWeek.Wednesday); set => SetDay(DayOfWeek.Wednesday, value); }
    public bool IsThursdaySelected { get => IsDaySelected(DayOfWeek.Thursday); set => SetDay(DayOfWeek.Thursday, value); }
    public bool IsFridaySelected { get => IsDaySelected(DayOfWeek.Friday); set => SetDay(DayOfWeek.Friday, value); }
    public bool IsSaturdaySelected { get => IsDaySelected(DayOfWeek.Saturday); set => SetDay(DayOfWeek.Saturday, value); }

    /// <summary>
    /// The seven chip rows, rendered by a BindableLayout. Each chip owns its command and reports
    /// its selected state from <see cref="CurrentCollection"/>; the page no longer repeats seven
    /// Border blocks with one DataTrigger each.
    /// </summary>
    public IReadOnlyList<WeekdayChip> Days { get; }

    public ICommand SaveCommand { get; }
    public ICommand ReapplyNowCommand { get; }
    public ICommand AddLocalFolderCommand { get; }

    /// <summary>
    /// Opens the system folder picker and adds what it returns. The pick-then-add decision used to
    /// sit in the page's event handler; the page now only forwards the tap.
    /// </summary>
    public ICommand PickLocalFolderCommand { get; }

    public ICommand AddSavedCloudAccountCommand { get; }
    public ICommand GoToSettingsCommand { get; }
    public ICommand RemoveFolderCommand { get; }

    /// <summary>
    /// Flips one weekday from the chip row. The schedule itself is unchanged: this only drives the
    /// existing per-day booleans that are written back to the collection on save.
    /// </summary>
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
        IDialogService? dialogService = null,
        IFolderPicker? folderPicker = null)
    {
        _scheduler = scheduler;
        _secureStorage = secureStorage;
        _cloudAccountService = cloudAccountService;
        _cacheManager = cacheManager;
        _providerResolver = providerResolver;
        _wallpaperActions = wallpaperActions;
        _dialogs = dialogService ?? new ShellDialogService();
        _folderPicker = folderPicker ?? FolderPicker.Default;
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
        AddLocalFolderCommand = new AsyncCommand<string>(async (path) => await AddLocalFolderAsync(path));
        PickLocalFolderCommand = new AsyncCommand(async () => await PickLocalFolderAsync());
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
                    // The same path was picked again with different credentials. Refresh the
                    // stored envelope instead of dropping it, otherwise the collection keeps
                    // using the old credentials and downloads keep failing with HTTP 401.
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

    /// <summary>
    /// Comparable form of a local folder path: trimmed, separators unified, trailing separator
    /// removed and any "."/".." segments resolved.
    /// </summary>
    private static string NormalizeFolderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var trimmed = path.Trim().Replace('\\', '/');
        try
        {
            var full = System.IO.Path.GetFullPath(trimmed);
            return full.TrimEnd('/');
        }
        catch (Exception)
        {
            // Not a valid filesystem path (a content:// URI, for instance): compare its text.
            return trimmed.TrimEnd('/');
        }
    }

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

    /// <summary>
    /// True while the collection on screen has never been saved. Autosaves are suppressed in that
    /// state: a switch flip or a folder add used to persist a half-edited collection the user never
    /// confirmed — created with IsEnabled already true and bypassing SaveAsync's trigger check.
    /// The explicit Save (and Apply now, which has to commit to apply) clear the flag.
    /// </summary>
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
                // Settings → Smart Auto-Framing stores the starting value for a new collection;
                // without reading it back the preference was saved and then never applied.
                AutoFramingEnabled = Microsoft.Maui.Storage.Preferences.Default.Get(
                    AppConstants.AutoFramingPreferenceKey, AppConstants.AutoFramingEnabledByDefault)
            };
        }

        FolderSources.Clear();
        foreach (var folder in CurrentCollection.Folders)
        {
            FolderSources.Add(folder);
        }
        RefreshDayProperties();
        OnPropertyChanged(nameof(IsTimerEnabled));
        OnPropertyChanged(nameof(IsScreenAwakeEnabled));
        OnPropertyChanged(nameof(IsOnRevealEnabled));
        OnPropertyChanged(nameof(IsOnHideEnabled));
        OnPropertyChanged(nameof(IsTimerVisible));
        OnPropertyChanged(nameof(IsAutoFramingEnabled));
        OnPropertyChanged(nameof(IsAvoidRecentRepeatsEnabled));
    }

    /// <summary>
    /// Autosaves one setting flip. The switch handlers used to carry identical try/catch copies with
    /// only the debug label differing; the label is now the argument.
    /// </summary>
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

    private async Task RefreshFramingFromStoreAsync()
    {
        // The framing editor persists directly to storage; re-fetch so this page's
        // stale in-memory copy never overwrites framing saved from the editor.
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
        // The collection exists now, so later edits to it may autosave as usual.
        _isNew = false;
        var collectionToCache = CurrentCollection;
        _ = Task.Run(async () =>
        {
            try
            {
                await _cacheManager.PreCacheCollectionAsync(collectionToCache, 10);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[PreCache Error]: {ex}");
            }
        });
        await ShellHelper.GoToAsync("..");
    }

    private async Task ReapplyNowAsync()
    {
        await RunBusyAsync(async () =>
        {
            if (CurrentCollection.TimerIntervalMinutes < 1)
                CurrentCollection.TimerIntervalMinutes = 1;

            CurrentCollection.Folders = FolderSources.ToList();
            await RefreshFramingFromStoreAsync();
            await _scheduler.SaveCollectionAsync(CurrentCollection);
            // Apply now has to commit the collection to disk for the rotation to find it.
            _isNew = false;
            await _cacheManager.PreCacheCollectionAsync(CurrentCollection, 1);

            string? selectedImage = null;

            foreach (var folder in CurrentCollection.Folders)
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
                        if (!string.IsNullOrEmpty(cached))
                        {
                            selectedImage = cached;
                            break;
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(selectedImage))
            {
                var outcome = await _wallpaperActions.ApplyCollectionImageAsync(CurrentCollection, selectedImage);
                if (outcome == WallpaperApplyOutcome.Applied)
                    await _dialogs.DisplayAlertAsync("Wallpaper Refreshed", $"Applied new wallpaper from '{CurrentCollection.Name}' to your device!", "OK");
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
    /// Picks a local folder and adds it. The picker call, the cancel/failure decision and the
    /// text-path fallback used to live in the page's Clicked handler; this keeps the page to a
    /// single command invocation.
    /// </summary>
    private async Task PickLocalFolderAsync()
    {
        string? path = null;
        try
        {
            var result = await _folderPicker.PickAsync(CancellationToken.None);
            if (result.IsSuccessful)
                path = result.Folder?.Path;
        }
        catch (Exception ex)
        {
            // Some hosts cannot run the toolkit picker at all. Falling back to a typed path keeps
            // "Add local folder" usable instead of silently doing nothing.
            System.Diagnostics.Debug.WriteLine($"[CollectionDetail FolderPicker Error]: {ex.Message}");
            path = await _dialogs.DisplayPromptAsync("Local Folder Path", "Enter local directory path on device:");
        }

        if (!string.IsNullOrEmpty(path))
            await AddLocalFolderAsync(path);
    }

    private async Task AddLocalFolderAsync(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;

        // The picker returns the same directory for every equivalent spelling ("/a/b",
        // "/a/b/", "/a/./b"), and adding it twice rotated the same pictures against themselves.
        var normalized = NormalizeFolderPath(path);
        if (FolderSources.Any(f => f.Type == StorageType.Local &&
                                   string.Equals(NormalizeFolderPath(f.PathOrUrl), normalized, StringComparison.OrdinalIgnoreCase)))
        {
            FolderSelectionStatusMessage = "That folder is already in this collection.";
            return;
        }

        var folder = new FolderSource
        {
            Name = System.IO.Path.GetFileName(path),
            PathOrUrl = path,
            Type = StorageType.Local
        };
        FolderSources.Add(folder);
        CurrentCollection.Folders = FolderSources.ToList();
        await SaveCollectionSafeAsync();

        System.Diagnostics.Debug.WriteLine($"[CollectionDetail] Local folder added: {folder.Name} — path: {folder.PathOrUrl}");

        FolderSelectionStatusMessage = $"✓ Local Folder Added: {folder.Name}";
    }

    private async Task AddSavedCloudAccountAsync()
    {
        var accounts = await _cloudAccountService.GetAllAccountsAsync();
        if (!accounts.Any())
        {
            await GoToSettingsAsync();
            return;
        }

        // Two accounts created with the same name produce identical labels, which made the
        // action sheet ambiguous and let an old record win the lookup below. The short id
        // keeps every entry selectable.
        string[] names = accounts.Select(CloudAccountResolver.DescribeForSelection).ToArray();
        string? choice = await _dialogs.DisplayActionSheetAsync("Select Saved Cloud Account", "Cancel", null, names);
        if (string.IsNullOrEmpty(choice) || choice == "Cancel") return;

        var selected = accounts.FirstOrDefault(a => CloudAccountResolver.DescribeForSelection(a) == choice);
        if (selected == null) return;

        // Only the account id travels on the route. The picker re-reads the account record,
        // so credentials edited in Settings always reach the folder browser.
        await ShellHelper.GoToAsync($"CloudFolderPickerPage?accountId={Uri.EscapeDataString(selected.Id)}");
    }

    private async Task GoToSettingsAsync()
    {
        // Settings is a tab root now, so switch stacks to it instead of pushing a second copy of
        // the page onto the current stack.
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
/// One weekday chip in the schedule row. Selection is read from the collection on every getter, so
/// saving, loading or toggling a day needs no second copy of the seven booleans.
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
