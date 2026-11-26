using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Screen_Painter.Models;

public class WallpaperCollection : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    [JsonPropertyName("id")]
    public string Id { get => _id; set { if (_id != value) { _id = value; OnPropertyChanged(); } } }
    private string _id = Guid.NewGuid().ToString();

    [JsonPropertyName("name")]
    public string Name { get => _name; set { if (_name != value) { _name = value; OnPropertyChanged(); } } }
    private string _name = "My Collection";

    [JsonPropertyName("isEnabled")]
    public bool IsEnabled { get => _isEnabled; set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(); } } }
    private bool _isEnabled = true;

    [JsonPropertyName("target")]
    public TargetScreen Target { get => _target; set { if (_target != value) { _target = value; OnPropertyChanged(); } } }
    private TargetScreen _target = TargetScreen.Both;

    [JsonPropertyName("trigger")]
    public TriggerType Trigger { get => _trigger; set { if (_trigger != value) { _trigger = value; OnPropertyChanged(); } } }
    private TriggerType _trigger = TriggerType.Timer;

    [JsonPropertyName("isTimerEnabled")]
    public bool IsTimerEnabled { get => _isTimerEnabled; set { if (_isTimerEnabled != value) { _isTimerEnabled = value; OnPropertyChanged(); } } }
    private bool _isTimerEnabled;

    [JsonPropertyName("isScreenAwakeEnabled")]
    public bool IsScreenAwakeEnabled { get => _isScreenAwakeEnabled; set { if (_isScreenAwakeEnabled != value) { _isScreenAwakeEnabled = value; OnPropertyChanged(); } } }
    private bool _isScreenAwakeEnabled;

    [JsonPropertyName("onVisibleMode")]
    public OnVisibleMode OnVisibleMode { get => _onVisibleMode; set { if (_onVisibleMode != value) { _onVisibleMode = value; OnPropertyChanged(); } } }
    private OnVisibleMode _onVisibleMode = OnVisibleMode.None;

    [JsonPropertyName("triggersMigrated")]
    public bool TriggersMigrated { get => _triggersMigrated; set { if (_triggersMigrated != value) { _triggersMigrated = value; OnPropertyChanged(); } } }
    private bool _triggersMigrated;

    public void MigrateTriggerIfNeeded()
    {
        if (_triggersMigrated)
            return;

        if (!_isTimerEnabled && !_isScreenAwakeEnabled && _onVisibleMode == OnVisibleMode.None)
        {
            if (_trigger == TriggerType.ScreenAwake)
                _isScreenAwakeEnabled = true;
            else if (_trigger == TriggerType.OnVisible)
                _onVisibleMode = OnVisibleMode.Reveal;
            else
                _isTimerEnabled = true;
        }

        _triggersMigrated = true;
    }

    [JsonPropertyName("timerIntervalMinutes")]
    public int TimerIntervalMinutes { get => _timerIntervalMinutes; set { if (_timerIntervalMinutes != value) { _timerIntervalMinutes = value; OnPropertyChanged(); } } }
    private int _timerIntervalMinutes = 15;

    [JsonPropertyName("isScheduleEnabled")]
    public bool IsScheduleEnabled { get => _isScheduleEnabled; set { if (_isScheduleEnabled != value) { _isScheduleEnabled = value; OnPropertyChanged(); } } }
    private bool _isScheduleEnabled = false;

    [JsonPropertyName("scheduleStartTime")]
    public TimeSpan ScheduleStartTime { get => _scheduleStartTime; set { if (_scheduleStartTime != value) { _scheduleStartTime = value; OnPropertyChanged(); } } }
    private TimeSpan _scheduleStartTime = new TimeSpan(0, 0, 0);

    [JsonPropertyName("scheduleEndTime")]
    public TimeSpan ScheduleEndTime { get => _scheduleEndTime; set { if (_scheduleEndTime != value) { _scheduleEndTime = value; OnPropertyChanged(); } } }
    private TimeSpan _scheduleEndTime = new TimeSpan(23, 59, 0);

    [JsonPropertyName("scheduleDays")]
    public List<DayOfWeek> ScheduleDays { get => _scheduleDays; set { if (_scheduleDays != value) { _scheduleDays = value; OnPropertyChanged(); } } }
    private List<DayOfWeek> _scheduleDays = new();

    [JsonPropertyName("folders")]
    public List<FolderSource> Folders { get => _folders; set { if (_folders != value) { _folders = value; OnPropertyChanged(); } } }
    private List<FolderSource> _folders = new();

    [JsonPropertyName("framingConfig")]
    public ImageFramingConfig FramingConfig { get => _framingConfig; set { if (_framingConfig != value) { _framingConfig = value; OnPropertyChanged(); } } }
    private ImageFramingConfig _framingConfig = new();

    /// <summary>
    /// When enabled, each wallpaper is analysed once for a face and the placement is adjusted for
    /// the device's real screen before applying. A manual per-image override still takes priority.
    /// </summary>
    [JsonPropertyName("autoFramingEnabled")]
    public bool AutoFramingEnabled { get => _autoFramingEnabled; set { if (_autoFramingEnabled != value) { _autoFramingEnabled = value; OnPropertyChanged(); } } }
    private bool _autoFramingEnabled;

    /// <summary>
    /// When enabled, a picture that was applied within the last few rotations or the last hour is
    /// passed over in favour of another one. A folder too small to satisfy the window falls back to
    /// its least recently shown picture rather than failing to rotate.
    /// </summary>
    [JsonPropertyName("avoidRecentRepeats")]
    public bool AvoidRecentRepeats { get => _avoidRecentRepeats; set { if (_avoidRecentRepeats != value) { _avoidRecentRepeats = value; OnPropertyChanged(); } } }
    private bool _avoidRecentRepeats = true;

    [JsonIgnore]
    public string? PreviewImagePath { get => _previewImagePath; set { if (_previewImagePath != value) { _previewImagePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(PreviewImageSource)); } } }
    private string? _previewImagePath;

    [JsonIgnore]
    public string? PreviewImageSource => PreviewImagePath;

    /// <summary>Cell 1 of the Browse collage; a thumbnail path, never the original picture.</summary>
    [JsonIgnore]
    public string? Preview1 { get => _preview1; set => SetPreview(ref _preview1, value, nameof(Preview1), nameof(HasPreview1)); }
    private string? _preview1;

    /// <summary>Cell 2 of the Browse collage; a thumbnail path, never the original picture.</summary>
    [JsonIgnore]
    public string? Preview2 { get => _preview2; set => SetPreview(ref _preview2, value, nameof(Preview2), nameof(HasPreview2)); }
    private string? _preview2;

    /// <summary>Cell 3 of the Browse collage; a thumbnail path, never the original picture.</summary>
    [JsonIgnore]
    public string? Preview3 { get => _preview3; set => SetPreview(ref _preview3, value, nameof(Preview3), nameof(HasPreview3)); }
    private string? _preview3;

    /// <summary>Cell 4 of the Browse collage; a thumbnail path, never the original picture.</summary>
    [JsonIgnore]
    public string? Preview4 { get => _preview4; set => SetPreview(ref _preview4, value, nameof(Preview4), nameof(HasPreview4)); }
    private string? _preview4;

    [JsonIgnore]
    public bool HasPreview1 => !string.IsNullOrEmpty(_preview1);

    [JsonIgnore]
    public bool HasPreview2 => !string.IsNullOrEmpty(_preview2);

    [JsonIgnore]
    public bool HasPreview3 => !string.IsNullOrEmpty(_preview3);

    [JsonIgnore]
    public bool HasPreview4 => !string.IsNullOrEmpty(_preview4);

    [JsonIgnore]
    public bool IsPreviewLoading { get => _isPreviewLoading; set { if (_isPreviewLoading != value) { _isPreviewLoading = value; OnPropertyChanged(); OnPropertyChanged(nameof(ShowPlaceholder)); } } }
    private bool _isPreviewLoading;

    [JsonIgnore]
    public bool HasPreview => HasPreview1 || HasPreview2 || HasPreview3 || HasPreview4;

    [JsonIgnore]
    public bool ShowPlaceholder => !_isPreviewLoading && !HasPreview;

    /// <summary>Sets one collage cell and raises the visibility flags derived from it.</summary>
    private void SetPreview(ref string? field, string? value, string previewProperty, string hasProperty)
    {
        if (field == value)
            return;

        field = value;
        OnPropertyChanged(previewProperty);
        OnPropertyChanged(hasProperty);
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(ShowPlaceholder));
    }

    /// <summary>
    /// Height of this collection's tile in the Browse bento grid, assigned by the view model from
    /// its position so the grid can alternate tall and short rows. Presentation only.
    /// </summary>
    [JsonIgnore]
    public double BentoTileHeight
    {
        get => _bentoTileHeight;
        set { if (_bentoTileHeight != value) { _bentoTileHeight = value; OnPropertyChanged(); } }
    }
    private double _bentoTileHeight = 236;
}
