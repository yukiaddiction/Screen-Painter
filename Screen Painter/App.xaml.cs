using Microsoft.Extensions.Logging;

namespace Screen_Painter
{
    public partial class App : Application
    {
        private readonly ILogger<App> _logger;
        private readonly Services.Imaging.FaceDetectionCache _detectionCache;

        // Injected rather than looked up: the composition root is the only thing that should know
        // how dependencies are built, and both of these are registered singletons.
        public App(ILogger<App> logger, Services.Imaging.FaceDetectionCache detectionCache)
        {
            _logger = logger;
            _detectionCache = detectionCache;
            InitializeComponent();

            var themePref = Microsoft.Maui.Storage.Preferences.Default.Get(AppConstants.AppThemePreferenceKey, AppConstants.DefaultAppTheme);
            UserAppTheme = themePref == AppConstants.DarkThemeValue ? AppTheme.Dark : AppTheme.Light;

            // Purge old log files off the UI thread; directory enumeration + file I/O
            // during startup can stall the first frame on slow storage.
            _ = System.Threading.Tasks.Task.Run(Screen_Painter.Services.Logging.FileLogger.PurgeOldLogs);

            _logger.LogInformation("App started — theme: {Theme}", themePref);
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new AppShell());

            // The face-detection cache coalesces its writes, so a detection learned in the last few
            // seconds before Android stops the process would otherwise be thrown away and paid for
            // again on the next rotation. The log writer buffers a batch the same way, and losing
            // the last lines before a kill is exactly when they matter most.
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