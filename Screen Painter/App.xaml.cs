using Microsoft.Extensions.Logging;

namespace Screen_Painter
{
    public partial class App : Application
    {
        private readonly ILogger<App> _logger;
        private readonly Services.Imaging.FaceDetectionCache _detectionCache;

        public App(ILogger<App> logger, Services.Imaging.FaceDetectionCache detectionCache)
        {
            _logger = logger;
            _detectionCache = detectionCache;
            InitializeComponent();

            var themePref = Microsoft.Maui.Storage.Preferences.Default.Get(AppConstants.AppThemePreferenceKey, AppConstants.DefaultAppTheme);
            UserAppTheme = themePref == AppConstants.DarkThemeValue ? AppTheme.Dark : AppTheme.Light;

            // Off the UI thread: log-directory I/O at startup can stall the first frame on slow storage.
            _ = System.Threading.Tasks.Task.Run(Screen_Painter.Services.Logging.FileLogger.PurgeOldLogs);

            _logger.LogInformation("App started — theme: {Theme}", themePref);
        }

        /// <summary>
        /// Flushes buffered caches and logs when the window stops, since Android may kill the
        /// process afterwards and the face-detection cache and log writer both coalesce writes.
        /// </summary>
        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new AppShell());

            window.Stopped += (_, _) => _ = FlushBuffersAsync();

            return window;
        }

        private async System.Threading.Tasks.Task FlushBuffersAsync()
        {
            try
            {
                await _detectionCache.FlushAsync();
            }
            catch (System.Exception ex)
            {
                _logger.LogWarning(ex, "Face detection cache flush failed");
            }

            try
            {
                await Screen_Painter.Services.Logging.FileLogger.FlushAsync();
            }
            catch (System.Exception ex)
            {
                _logger.LogWarning(ex, "Log flush failed");
            }
        }
    }
}