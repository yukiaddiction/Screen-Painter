using Microsoft.Extensions.Logging;

namespace Screen_Painter
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();

            var themePref = Microsoft.Maui.Storage.Preferences.Default.Get(AppConstants.AppThemePreferenceKey, AppConstants.DefaultAppTheme);
            UserAppTheme = themePref == AppConstants.DarkThemeValue ? AppTheme.Dark : AppTheme.Light;

            // Purge old log files off the UI thread; directory enumeration + file I/O
            // during startup can stall the first frame on slow storage.
            _ = System.Threading.Tasks.Task.Run(Screen_Painter.Services.Logging.FileLogger.PurgeOldLogs);

            ServiceAccessor.GetService<Microsoft.Extensions.Logging.ILogger<App>>()
                ?.LogInformation("App started — theme: {Theme}", themePref);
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

        private static async System.Threading.Tasks.Task FlushBuffersAsync()
        {
            await FlushFaceDetectionCacheAsync();

            try
            {
                await Screen_Painter.Services.Logging.FileLogger.FlushAsync();
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Log flush failed]: {ex.Message}");
            }
        }

        private static async System.Threading.Tasks.Task FlushFaceDetectionCacheAsync()
        {
            try
            {
                var cache = ServiceAccessor.GetService<Services.Imaging.FaceDetectionCache>();
                if (cache != null)
                    await cache.FlushAsync();
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Face detection cache flush failed]: {ex.Message}");
            }
        }
    }
}